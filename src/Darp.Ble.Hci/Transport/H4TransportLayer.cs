using System.Buffers;
using System.IO.Ports;
using System.Threading.Channels;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci.Transport;

/// <summary> The received HCI packet </summary>
/// <param name="packetType"> The type of the HCI packet </param>
/// <param name="pdu"> The pdu </param>
public readonly ref struct HciPacket(HciPacketType packetType, ReadOnlySpan<byte> pdu)
{
    /// <summary>Gets the HCI packet type.</summary>
    public HciPacketType PacketType { get; } = packetType;

    /// <summary>Gets the packet body without the packet type byte (header + payload).</summary>
    public ReadOnlySpan<byte> Pdu { get; } = pdu;
}

/// <summary> A transport layer which sends HCI packets via a <see cref="SerialPort"/> </summary>
public sealed class H4TransportLayer : ITransportLayer
{
    private readonly ILogger<H4TransportLayer>? _logger;
    private readonly Func<Stream> _open;
    private readonly Action _close;

    // Each packet is serialized into a pooled array when it is queued, so the caller may reuse its buffers at once
    private readonly Channel<(byte[] Bytes, int Length)> _txQueue = Channel.CreateUnbounded<(byte[], int)>(
        new UnboundedChannelOptions { SingleReader = true }
    );
    private readonly CancellationTokenSource _cancelSource = new();

    // Set once disposal started; the loops then end without reporting a failure
    private bool _isDisposing;

    // Set by the first that ends the transport: a loop that fails, which reports it, or the disposal. Only that one closes
    // the port, so a disposal from inside the report does not wait for a close that may never return
    private int _isEnding;

    // The loops, set once by InitializeAsync; disposal waits for them
    private Task? _rxTask;
    private Task? _txTask;

    /// <summary> Initializes a new transport. The port opens with <see cref="InitializeAsync"/> </summary>
    /// <param name="portName"> The name of the serial port </param>
    /// <param name="logger"> An optional logger </param>
    public H4TransportLayer(string portName, ILogger<H4TransportLayer>? logger)
    {
#pragma warning disable CA2000 // Closed with the transport
        var port = new SerialPort(portName);
#pragma warning restore CA2000
        _open = () =>
        {
            port.Open();
            return port.BaseStream;
        };
        _close = port.Close;
        _logger = logger;
    }

    /// <summary> Initializes a new transport on any stream, so tests need no serial port </summary>
    /// <param name="open"> Opens the port. Called once </param>
    /// <param name="close"> Closes the port, which ends its pending reads and writes. Called at most once </param>
    /// <param name="logger"> An optional logger </param>
    internal H4TransportLayer(Func<Stream> open, Action close, ILogger<H4TransportLayer>? logger)
    {
        _open = open;
        _close = close;
        _logger = logger;
    }

    private CancellationToken StopToken => _cancelSource.Token;

    /// <inheritdoc />
    public ValueTask InitializeAsync(
        Action<HciPacket> onReceived,
        Action<Exception> onError,
        CancellationToken cancellationToken
    )
    {
        if (_txTask is not null || _rxTask is not null)
            throw new InvalidOperationException("Initialization can only be done once");
        Stream stream = _open();
        // The loops wait until both are stored: one may fail at once, and a disposal from inside its report waits for them
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _txTask = Task.Run(() => RunTx(stored.Task, stream, onError), cancellationToken);
        _rxTask = Task.Run(() => RunRx(stored.Task, stream, onReceived, onError), cancellationToken);
        stored.SetResult();
        return ValueTask.CompletedTask;
    }

    private void ReportTransportFailure(Exception exception, string direction, Action<Exception> onError)
    {
        if (Interlocked.Exchange(ref _isEnding, 1) != 0)
            return;

        // The host has to learn about the failure whatever else goes wrong here: the app's logger may throw, and closing
        // the port of a device that was unplugged may never return, so that comes last
        try
        {
            if (exception is InvalidH4PacketTypeException invalid)
                _logger?.LogPacketReceivingUnknownPacket((byte)invalid.Type, invalid.Remaining);
            _logger?.LogH4TransportWithError(exception, direction, exception.Message);
        }
        finally
        {
            try
            {
                // Throws only what a callback on the token throws; those of the loops and of the serial port do not
                _cancelSource.Cancel();
                onError(exception);
            }
            finally
            {
                // After the report: a refused packet tells the host that the transport failed too, but not why
                _txQueue.Writer.TryComplete();
                ClosePort();
            }
        }
    }

    /// <summary> Closes the port, which interrupts pending reads and writes; on Windows they do not honor the token </summary>
    private void ClosePort()
    {
        try
        {
            _close();
        }
        catch
        {
            // The port is given up either way
        }
    }

    private async Task RunTx(Task start, Stream stream, Action<Exception> onError)
    {
        await start.ConfigureAwait(false);
        try
        {
            // Ends when the queue is completed. Cancelling the read of a channel can lose the packet it just took
            await foreach ((byte[] bytes, int length) in _txQueue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    // Once the transport ended, the packets left are only taken out of the queue
                    if (!StopToken.IsCancellationRequested)
                        await stream.WriteAsync(bytes.AsMemory(0, length), StopToken).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bytes);
                }
            }
            if (_isDisposing)
                _logger?.LogH4TransportDisconnected("Tx");
        }
#pragma warning disable CA1031 // We want to catch any exception here to make sure we dont accidentally kill the app
        catch (Exception e)
        {
            if (_isDisposing)
            {
                _logger?.LogH4TransportDisconnected("Tx");
                return;
            }
            ReportTransportFailure(e, "Tx", onError);
        }
#pragma warning restore CA1031
    }

    private async Task RunRx(Task start, Stream stream, Action<HciPacket> onReceived, Action<Exception> onError)
    {
        await start.ConfigureAwait(false);
        try
        {
            var reader = new H4PacketReader(stream);
            await reader.RunAsync(onReceived, StopToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031
        catch (Exception e)
        {
            if (_isDisposing)
            {
                _logger?.LogH4TransportDisconnected("Rx");
                return;
            }

            ReportTransportFailure(e, "Rx", onError);
        }
#pragma warning restore CA1031
    }

    /// <inheritdoc />
    public void Enqueue(IHciPacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        ObjectDisposedException.ThrowIf(_isDisposing, this);
        int length = 1 + packet.GetByteCount();
        byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
        var isQueued = false;
        try
        {
            bytes[0] = (byte)packet.PacketType;
            if (!packet.TryWriteLittleEndian(bytes.AsSpan(1, length - 1)))
            {
                _logger?.LogPacketSendingErrorEncoding(packet);
                throw new HciException($"The packet of type {packet.PacketType} could not be encoded");
            }
            isQueued = _txQueue.Writer.TryWrite((bytes, length));
            if (!isQueued)
                throw new HciException("The transport failed or was disposed and takes no more packets");
        }
        finally
        {
            // Once queued, the array belongs to the sending loop, or to the disposal if it is never sent
            if (!isQueued)
                ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_isDisposing)
            return;
        _isDisposing = true;
        // First, so a packet that is being encoded right now is refused; nothing would send it
        _txQueue.Writer.TryComplete();
        // Cancel the token first to signal cancellation
        await _cancelSource.CancelAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _isEnding, 1) == 0)
            ClosePort();
        // Wait for the loops; after a failure the one that reports it closes the port at its end
        if (_rxTask is not null)
            await _rxTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_txTask is not null)
            await _txTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _cancelSource.Dispose();
        // Packets that were never written still hold pooled arrays
        while (_txQueue.Reader.TryRead(out (byte[] Bytes, int Length) unsent))
            ArrayPool<byte>.Shared.Return(unsent.Bytes);
        _logger?.LogH4TransportDisposed();
    }
}
