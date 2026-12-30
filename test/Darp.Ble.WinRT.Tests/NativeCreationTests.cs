using Darp.Ble.Testing;
using Darp.Ble.WinRT.Connections;
using Shouldly;

namespace Darp.Ble.WinRT.Tests;

/// <summary> An object Windows creates belongs to who waits for it, or it is released </summary>
public sealed class NativeCreationTests
{
    [Fact]
    public async Task ACancelledWait_EndsAtOnce_AndTheLateObjectIsReleased()
    {
        var creating = new TaskCompletionSource<Native?>();
        var native = new Native();
        using var cancel = new CancellationTokenSource();
        Task<Native?> waiting = NativeCreation.WaitAsync(creating.Task, cancel.Token);

        await cancel.CancelAsync();

        OperationCanceledException cancelled = await Should.ThrowAsync<OperationCanceledException>(
            waiting.WithWatchdog()
        );
        cancelled.CancellationToken.ShouldBe(cancel.Token);
        creating.SetResult(native);
        await native.Released.WithWatchdog();
    }

    private sealed class Native : IDisposable
    {
        private readonly TaskCompletionSource _released = new();

        public Task Released => _released.Task;

        public void Dispose() => _released.SetResult();
    }
}
