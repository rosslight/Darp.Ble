using System.Runtime.ExceptionServices;

namespace Darp.Ble;

/// <summary> Runs every step of a disposal, also after one failed, and then reports what failed </summary>
/// <remarks> A step logs what a backend could not undo itself; what still fails here is unexpected, e.g. the app's logger </remarks>
internal sealed class DisposalSteps
{
    private readonly List<Exception> _failures = [];

    public async Task RunAsync(Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _failures.Add(e);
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
            _failures.Add(e);
        }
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
