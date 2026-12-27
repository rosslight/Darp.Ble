using System.Runtime.ExceptionServices;

namespace Darp.Ble;

/// <summary> Runs every step of a disposal, also after one failed, and then reports what failed </summary>
/// <remarks> A step logs what a backend could not undo itself; what still fails here is unexpected, e.g. the app's logger </remarks>
internal sealed class DisposalSteps
{
    // Guards the list: steps that run at the same time fail on any thread
    private readonly Lock _lock = new();
    private readonly List<Exception> _failures = [];

    /// <summary> Starts all steps before it waits for any, so one that takes long, e.g. for a peer out of range, does not delay the others </summary>
    public Task RunAllAsync(IEnumerable<Func<Task>> steps) => Task.WhenAll(steps.Select(RunAsync));

    public async Task RunAsync(Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            AddFailure(e);
        }
    }

    public void Run(Action step)
    {
        try
        {
            step();
        }
        catch (Exception e)
        {
            AddFailure(e);
        }
    }

    private void AddFailure(Exception failure)
    {
        lock (_lock)
            _failures.Add(failure);
    }

    /// <summary> Throws a single failure as it is and several as an <see cref="AggregateException"/>; call it after the last step </summary>
    public void ThrowIfAnyFailed()
    {
        if (_failures.Count == 1)
            ExceptionDispatchInfo.Throw(_failures[0]);
        if (_failures.Count > 1)
            throw new AggregateException("Several steps of the disposal failed", _failures);
    }
}
