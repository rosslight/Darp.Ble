using Darp.Ble.WinRT.Connections;
using Shouldly;

namespace Darp.Ble.WinRT.Tests;

/// <summary> An object Windows creates belongs to who waits for it, or it is released </summary>
public sealed class NativeCreationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private readonly TaskCompletionSource<Native?> _creating = new();
    private readonly Native _native = new();

    [Fact]
    public async Task AnObjectThatComesInTime_BelongsToTheCaller()
    {
        using var cancel = new CancellationTokenSource();
        Task<Native?> waiting = NativeCreation.WaitAsync(_creating.Task, cancel.Token);

        _creating.SetResult(_native);

        (await waiting).ShouldBeSameAs(_native);
        await cancel.CancelAsync();
        _native.Released.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task ACancelledWait_EndsAtOnce_AndTheLateObjectIsReleased()
    {
        using var cancel = new CancellationTokenSource();
        Task<Native?> waiting = NativeCreation.WaitAsync(_creating.Task, cancel.Token);

        await cancel.CancelAsync();

        var cancelled = await Should.ThrowAsync<OperationCanceledException>(waiting.WaitAsync(Patience));
        cancelled.CancellationToken.ShouldBe(cancel.Token);
        _creating.SetResult(_native);
        await _native.Released.WaitAsync(Patience, TestContext.Current.CancellationToken);
    }

    private sealed class Native : IDisposable
    {
        private readonly TaskCompletionSource _released = new();

        public Task Released => _released.Task;

        public void Dispose() => _released.SetResult();
    }
}
