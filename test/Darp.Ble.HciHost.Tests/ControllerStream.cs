using System.Buffers.Binary;
using System.Threading.Channels;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;

namespace Darp.Ble.HciHost.Tests;

/// <summary> The bytes of a controller that answers the setup, seen from the host </summary>
/// <param name="onRead"> Called with the token of each read </param>
/// <param name="closingFailure"> What closing the stream throws once it is closed </param>
internal sealed class ControllerStream(Action<CancellationToken>? onRead = null, Exception? closingFailure = null)
    : MemoryStream
{
    private readonly Action<CancellationToken>? _onRead = onRead;
    private readonly Exception? _closingFailure = closingFailure;
    private readonly Channel<byte[]> _toHost = Channel.CreateUnbounded<byte[]>();

    /// <summary> How often the host closed the stream </summary>
    public int CloseCount { get; private set; }

    /// <summary> The host reads these bytes next, whether they are a packet or not </summary>
    public void Push(params byte[] bytes) => _toHost.Writer.TryWrite(bytes);

    /// <summary> The controller goes away: the host reads the end of the stream </summary>
    public void End() => _toHost.Writer.TryComplete();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var opCode = (HciOpCode)BinaryPrimitives.ReadUInt16LittleEndian(buffer.Span[1..]);
        string parameters = FakeController.DefaultCommandCompletes.Single(answer => answer.OpCode == opCode).Parameters;
        byte[] answer = Convert.FromHexString(parameters);
        _toHost.Writer.TryWrite([0x04, 0x0E, (byte)answer.Length, .. answer]);
        return ValueTask.CompletedTask;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _onRead?.Invoke(cancellationToken);
        // Only closing the stream ends the read
        if (!await _toHost.Reader.WaitToReadAsync(CancellationToken.None))
            return 0;
        _toHost.Reader.TryRead(out byte[]? bytes);
        bytes.CopyTo(buffer);
        return bytes?.Length ?? 0;
    }

    public override async ValueTask DisposeAsync()
    {
        CloseCount++;
        _toHost.Writer.TryComplete(new IOException("Closed"));
        await base.DisposeAsync();
        if (_closingFailure is not null)
            throw _closingFailure;
    }
}
