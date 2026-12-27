using Microsoft.Extensions.Time.Testing;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// A fake clock for tests in which the host moves the deadline of a command. When the clock reaches a deadline just while
/// it is moved, a timer of <see cref="FakeTimeProvider"/> is changed and disposed at once, and a later advance throws a
/// <see cref="NullReferenceException"/>. Here these two wait for each other
/// </summary>
internal sealed class LockingFakeTimeProvider : FakeTimeProvider
{
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        new LockingTimer(base.CreateTimer(callback, state, dueTime, period));

    private sealed class LockingTimer(ITimer timer) : ITimer
    {
        private readonly ITimer _timer = timer;
        private readonly Lock _lock = new();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_lock)
                return _timer.Change(dueTime, period);
        }

        public void Dispose()
        {
            lock (_lock)
                _timer.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
