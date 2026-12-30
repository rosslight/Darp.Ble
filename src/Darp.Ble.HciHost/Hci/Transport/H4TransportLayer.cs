using System.Buffers;
using System.Threading.Channels;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci.Transport;

/// <summary> The received HCI packet </summary>
/// <param name="packetType"> The type of the HCI packet </param>
/// <param name="pdu"> The pdu </param>
internal readonly ref struct HciPacket(HciPacketType packetType, ReadOnlySpan<byte> pdu)
{
    /// <summary>Gets the HCI packet type.</summary>
    public HciPacketType PacketType { get; } = packetType;

    /// <summary>Gets the packet body without the packet type byte (header + payload).</summary>
    public ReadOnlySpan<byte> Pdu { get; } = pdu;
}

/// <summary> Exchanges HCI packets in the UART (H4) format over a stream of bytes </summary>
internal sealed class H4TransportLayer : ITransportLayer
{
    private readonly HciSettings _settings;
    private readonly ILogger<H4TransportLayer>? _logger;
    private readonly Stream _stream;

    // Each packet is serialized into a pooled array when it is queued, so the caller may reuse its buffers at once
    private readonly Channel<(byte[] Bytes, int Length)> _txQueue = Channel.CreateUnbounded<(byte[], int)>(
        new UnboundedChannelOptions { SingleReader = true }
    );

    // Set once the transport ended: no packet is written or handed over anymore
    private volatile bool _isStopped;

    // For the reads and writes of the stream. Cancelled after the stream was closed, so nothing depends on what the app's
    // callbacks on it do. Closing has to end the reads and writes; this helps with a stream where it does not
    private readonly CancellationTokenSource _streamSource = new();

    // Set once disposal started; the loops then end without reporting a failure
    private bool _isDisposing;

    // Set by the first that ends the transport: a loop that fails, which reports it, or the disposal. Only that one closes
    // the stream, so a disposal from inside the report does not wait for a close that may never return
    private int _isEnding;

    // The loops, set once by InitializeAsync; disposal waits for them
    private Task? _rxTask;
    private Task? _txTask;

    /// <summary> Initializes a new transport. If its start fails, dispose it without sending anything </summary>
    /// <param name="stream"> The open stream. The transport owns it and closes it, which has to end pending reads and writes </param>
    /// <param name="settings"> What logs may contain </param>
    /// <param name="logger"> An optional logger </param>
    public H4TransportLayer(Stream stream, HciSettings settings, ILogger<H4TransportLayer>? logger)
    {
        _stream = stream;
        _settings = settings;
        _logger = logger;
    }

    /// <inheritdoc />
    public ValueTask InitializeAsync(
        Action<HciPacket> onReceived,
        Action<Exception> onError,
        CancellationToken cancellationToken
    )
    {
        if (_txTask is not null || _rxTask is not null)
            throw new InvalidOperationException("Initialization can only be done once");
        ObjectDisposedException.ThrowIf(_isDisposing, this);
        cancellationToken.ThrowIfCancellationRequested();
        // The loops wait until both are stored: one may fail at once, and a disposal from inside its report waits for them
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _txTask = Task.Run(() => RunTx(stored.Task, onError), CancellationToken.None);
        _rxTask = Task.Run(() => RunRx(stored.Task, onReceived, onError), CancellationToken.None);
        stored.SetResult();
        return ValueTask.CompletedTask;
    }

    private async Task ReportTransportFailureAsync(Exception exception, string direction, Action<Exception> onError)
    {
        if (Interlocked.Exchange(ref _isEnding, 1) != 0)
            return;

        try
        {
            _isStopped = true;
            // Before the log, which takes time: the owners of the links wait for the report
            onError(exception);
            if (exception is InvalidH4PacketTypeException invalid)
                _logger?.LogPacketReceivingUnknownPacket((byte)invalid.Type, _settings.Shown(invalid.Remaining));
            _logger?.LogH4TransportWithError(_settings.Exception(exception), direction, _settings.Describe(exception));
        }
        finally
        {
            // After the report: a refused packet tells the host that the transport failed too, but not why. Closing the
            // stream of a device that was unplugged may never return, so it comes last
            _txQueue.Writer.TryComplete();
            await CloseStreamAsync().ConfigureAwait(false);
        }
    }

    /// <summary> Closes the stream, which ends its pending reads and writes </summary>
    private async ValueTask CloseStreamAsync()
    {
        List<Exception> failures = [];
        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The stream is given up either way
        catch (Exception e)
        {
            failures.Add(e);
        }
        try
        {
            await _streamSource.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            failures.Add(e);
        }
#pragma warning restore CA1031
        // Last: a stream that failed to close may need the token to end its reads and writes
        foreach (Exception failure in failures)
            _logger?.LogH4StreamCloseFailed(_settings.Exception(failure));
    }

    private async Task RunTx(Task start, Action<Exception> onError)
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
                    if (!_isStopped)
                        await _stream.WriteAsync(bytes.AsMemory(0, length), _streamSource.Token).ConfigureAwait(false);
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
            await ReportTransportFailureAsync(e, "Tx", onError).ConfigureAwait(false);
        }
#pragma warning restore CA1031
    }

    private async Task RunRx(Task start, Action<HciPacket> onReceived, Action<Exception> onError)
    {
        await start.ConfigureAwait(false);
        try
        {
            var reader = new H4PacketReader(_stream);
            await reader
                .RunAsync(
                    packet =>
                    {
                        if (!_isStopped)
                            onReceived(packet);
                    },
                    _streamSource.Token
                )
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031
        catch (Exception e)
        {
            if (_isDisposing)
            {
                _logger?.LogH4TransportDisconnected("Rx");
                return;
            }

            await ReportTransportFailureAsync(e, "Rx", onError).ConfigureAwait(false);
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
                _logger?.LogPacketSendingErrorEncoding(_settings.Shown(packet));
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
        _isStopped = true;
        if (Interlocked.Exchange(ref _isEnding, 1) == 0)
            await CloseStreamAsync().ConfigureAwait(false);
        // Wait for the loops; after a failure the one that reports it closes the stream at its end
        if (_rxTask is not null)
            await _rxTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_txTask is not null)
            await _txTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _streamSource.Dispose();
        // Packets that were never written still hold pooled arrays
        while (_txQueue.Reader.TryRead(out (byte[] Bytes, int Length) unsent))
            ArrayPool<byte>.Shared.Return(unsent.Bytes);
        _logger?.LogH4TransportDisposed();
    }
}
