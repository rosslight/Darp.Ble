using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What a step may throw is unexpected; the steps after it release what is left all the same </summary>
public sealed class DisposalStepsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task EveryStepRuns_AndWhatFailedIsThrownAfterTheLast(int failing)
    {
        InvalidOperationException[] failures =
        [
            .. Enumerable.Range(0, failing).Select(i => new InvalidOperationException($"Step {i} failed")),
        ];
        var steps = new DisposalSteps();
        var hasRunAll = false;

        foreach (InvalidOperationException failure in failures)
            await steps.RunAsync(() => Task.FromException(failure));
        steps.Run(() => hasRunAll = true);

        Exception thrown = Should.Throw<Exception>(steps.ThrowIfAnyFailed);
        hasRunAll.ShouldBeTrue();
        if (failing == 1)
            thrown.ShouldBeSameAs(failures[0]);
        else
            thrown.ShouldBeOfType<AggregateException>().InnerExceptions.ShouldBe(failures);
    }
}
