using System.Buffers.Binary;
using System.Threading.Channels;
using Darp.Ble.Hci.Package;

namespace Darp.Ble.HciHost.Tests.Fakes;

/// <summary> The bytes of a controller that answers the setup, seen from the host </summary>
internal sealed class ControllerStream : MemoryStream
{
    private readonly Channel<byte[]> _toHost = Channel.CreateUnbounded<byte[]>();

    // What the last read had no space for
    private ReadOnlyMemory<byte> _rest;

    /// <summary> What closing the stream waits for once it is closed, and fails with </summary>
    public Task Closing { get; init; } = Task.CompletedTask;

    /// <summary> Whether the controller leaves commands without an answer </summary>
    public bool IsSilent { get; set; }

    /// <summary> How often the host closed the stream </summary>
    public int CloseCount { get; private set; }

    /// <summary> The host gets these bytes with its next read, whether they are a packet or not </summary>
    public void Push(params byte[] bytes) => _toHost.Writer.TryWrite(bytes);

    /// <summary> The host reads this packet next </summary>
    public void Push(HciMessage message) => Push([(byte)message.Type, .. message.PduBytes]);

    /// <summary> The controller goes away: the host reads the end of the stream </summary>
    public void End() => _toHost.Writer.TryComplete();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (IsSilent || (HciPacketType)buffer.Span[0] is not HciPacketType.HciCommand)
            return ValueTask.CompletedTask;
        var opCode = (HciOpCode)BinaryPrimitives.ReadUInt16LittleEndian(buffer.Span[1..]);
        string parameters = FakeController.DefaultCommandCompletes.Single(answer => answer.OpCode == opCode).Parameters;
        Push(HciMessage.CommandCompleteEventToHost(parameters));
        return ValueTask.CompletedTask;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Only closing the stream ends the read
        while (_rest.IsEmpty)
        {
            if (!await _toHost.Reader.WaitToReadAsync(CancellationToken.None))
                return 0;
            if (_toHost.Reader.TryRead(out byte[]? bytes))
                _rest = bytes;
        }
        int count = Math.Min(buffer.Length, _rest.Length);
        _rest[..count].CopyTo(buffer);
        _rest = _rest[count..];
        return count;
    }

    public override async ValueTask DisposeAsync()
    {
        CloseCount++;
        _toHost.Writer.TryComplete(new IOException("Closed"));
        await base.DisposeAsync();
        await Closing;
    }
}
