using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Holds the library up inside its logger. Disposing releases it, so a test that fails does not block the library </summary>
internal sealed class LogHold(LogPoint point) : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly LogPoint _point = point;
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new();
    private bool _isCutShort;

    /// <summary> Completes once the library waits; fails when it does not in time </summary>
    public Task ReachedAsync() => _reached.Task.WithWatchdog($"the log event {_point}");

    /// <summary> Lets the library go on; fails when it did so before, as what the test did meanwhile proves nothing then </summary>
    public void Release()
    {
        Volatile
            .Read(ref _isCutShort)
            .ShouldBeFalse($"The logger waited longer than {Limit} at the log event {_point}");
        _released.TrySetResult();
    }

    public void Dispose() => _released.TrySetResult();

    internal void Hold()
    {
        _reached.SetResult();
        if (!_released.Task.Wait(Limit, CancellationToken.None))
            Volatile.Write(ref _isCutShort, value: true);
    }
}
