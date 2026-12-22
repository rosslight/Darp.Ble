using Darp.Ble.WinRT.Gatt;
using Shouldly;

namespace Darp.Ble.WinRT.Tests;

/// <summary> Handing requests over in the order Windows raised them </summary>
public sealed class RequestOrderTests
{
    private readonly RequestOrder _order = new();
    private readonly List<string> _handedOver = [];

    [Fact]
    public async Task RequestsWhoseValuesArriveInAnyOrder_AreHandedOverInTheOrderTheyWereRaised()
    {
        var first = new TaskCompletionSource<string?>();
        var second = new TaskCompletionSource<string?>();
        var third = new TaskCompletionSource<string?>();
        Task[] requests = [RequestAsync(first.Task), RequestAsync(second.Task), RequestAsync(third.Task)];

        third.SetResult("third");
        second.SetResult("second");
        first.SetResult("first");

        await FinishAsync(requests);
        _handedOver.ShouldBe(["first", "second", "third"]);
    }

    [Fact]
    public async Task AWithdrawnRequest_DoesNotLetTheNextOnePassAnEarlierOne()
    {
        var first = new TaskCompletionSource<string?>();
        Task[] requests =
        [
            RequestAsync(first.Task),
            RequestAsync(Task.FromResult<string?>(null)),
            RequestAsync(Task.FromResult<string?>("third")),
        ];

        first.SetResult("first");

        await FinishAsync(requests);
        _handedOver.ShouldBe(["first", "third"]);
    }

    /// <summary> A request as Windows raises it: its value comes later, or null when it was withdrawn </summary>
    private async Task RequestAsync(Task<string?> value)
    {
        using RequestOrder.Turn turn = _order.Take();
        if (await value is not { } fetched)
            return;
        await turn.Earlier;
        _handedOver.Add(fetched);
    }

    private static Task FinishAsync(Task[] requests) =>
        Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
}
