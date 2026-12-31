namespace Darp.Ble.HciHost.Tests.Hci.Transport;

/// <summary> Runs an action when it is closed, which may take as long as the test wants </summary>
internal sealed class ClosingStream(Stream stream, Action onClose) : MemoryStream
{
    private readonly Stream _stream = stream;
    private readonly Action _onClose = onClose;

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _stream.ReadAsync(buffer, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        _stream.WriteAsync(buffer, cancellationToken);

    public override ValueTask DisposeAsync()
    {
        _onClose();
        return ValueTask.CompletedTask;
    }
}
