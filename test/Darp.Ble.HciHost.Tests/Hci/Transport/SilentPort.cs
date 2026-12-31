using System.Threading.Tasks.Sources;

namespace Darp.Ble.HciHost.Tests.Hci.Transport;

/// <summary> A port from which nothing arrives. Its reads and writes stay pending until it breaks, whatever their token does </summary>
internal sealed class SilentPort : MemoryStream
{
    private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PendingWrite _write = new();

    /// <summary> Completes with the first read </summary>
    public Task Reading => _reading.Task;

    /// <summary> Completes once the first write is awaited </summary>
    public Task Written => _write.Awaited;

    /// <summary> Fails the pending read and write, and all that follow </summary>
    public void Break()
    {
        BreakReading();
        BreakWriting();
    }

    /// <summary> Fails the pending read, and all that follow </summary>
    public void BreakReading() => _read.TrySetException(new IOException("The port is gone"));

    /// <summary> Fails the pending write, and all that follow. What awaits it goes on inside this call </summary>
    public void BreakWriting() => _write.Fail(new IOException("The port is gone"));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _reading.TrySetResult();
        return new ValueTask<int>(_read.Task);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        new(_write, token: 0);

    /// <summary> Unlike a task, tells when it is awaited, and always continues what awaits it inside <see cref="Fail"/> </summary>
    private sealed class PendingWrite : IValueTaskSource
    {
        private readonly TaskCompletionSource _awaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ManualResetValueTaskSourceCore<int> _core;

        public Task Awaited => _awaited.Task;

        public void Fail(Exception exception) => _core.SetException(exception);

        public void GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags
        )
        {
            _core.OnCompleted(continuation, state, token, flags);
            _awaited.TrySetResult();
        }
    }
}
