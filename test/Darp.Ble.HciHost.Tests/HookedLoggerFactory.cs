using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// An app's logger that acts at the moment the library logs an event, on the thread that logs it. So a test can stage what
/// happens right there. A hook is armed once it is added. One that never fired staged nothing, so
/// <see cref="LogHooksHaveToFireAttribute"/> fails its test
/// </summary>
internal sealed class HookedLoggerFactory : ILoggerFactory
{
    private readonly RecordingLoggerFactory _logs;
    private readonly List<Hook> _hooks = [];

    public HookedLoggerFactory()
    {
        _logs = new RecordingLoggerFactory(onLog: OnLog);
        LogHooksHaveToFireAttribute.Watch(this);
    }

    /// <summary> Runs the action the next time the event is logged; an exception reaches the library </summary>
    public void OnNext(LogPoint point, Action action) => Add(point, action, isOnce: true);

    /// <summary> Runs the action each time the event is logged from now on; an exception reaches the library </summary>
    public void OnEach(LogPoint point, Action action) => Add(point, action, isOnce: false);

    /// <summary> Completes the next time the event is logged </summary>
    public Task NextAsync(LogPoint point)
    {
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OnNext(point, logged.SetResult);
        return logged.Task;
    }

    /// <summary> Lets the library wait inside its logger, the next time the event is logged, until the test releases it </summary>
    public LogHold HoldNext(LogPoint point)
    {
        var hold = new LogHold(point);
        OnNext(point, hold.Hold);
        return hold;
    }

    /// <summary> Fails when an event that a hook waits for was not logged; reports each hook once </summary>
    public void ShouldHaveFired()
    {
        List<LogPoint> missed;
        lock (_hooks)
        {
            missed = [.. _hooks.Where(hook => !hook.HasFired).Select(hook => hook.Point)];
            _hooks.RemoveAll(hook => !hook.HasFired);
        }
        if (missed.Count > 0)
            Assert.Fail($"The test acts at log events that did not come: {string.Join(", ", missed)}");
    }

    public ILogger CreateLogger(string categoryName) => _logs.CreateLogger(categoryName);

    public void AddProvider(ILoggerProvider provider) { }

    public void Dispose() => _logs.Dispose();

    private void Add(LogPoint point, Action action, bool isOnce)
    {
        lock (_hooks)
            _hooks.Add(new Hook(point, action, isOnce));
    }

    private void OnLog(RecordingLoggerFactory.Entry entry)
    {
        List<Hook> due;
        lock (_hooks)
        {
            due = [.. _hooks.Where(hook => !(hook.IsOnce && hook.HasFired) && hook.Point.Matches(entry))];
            due.ForEach(hook => hook.HasFired = true);
        }
        due.ForEach(hook => hook.Action());
    }

    private sealed class Hook(LogPoint point, Action action, bool isOnce)
    {
        public LogPoint Point { get; } = point;
        public Action Action { get; } = action;
        public bool IsOnce { get; } = isOnce;
        public bool HasFired { get; set; }
    }
}
