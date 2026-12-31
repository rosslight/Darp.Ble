using Darp.Ble.Data;
using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary>
/// A call its caller cancels throws with the caller's token, so <c>when (e.CancellationToken == token)</c> finds it,
/// whatever token the core waited with
/// </summary>
public sealed class CallerCancellationTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly CancellationTokenSource _caller = new();

    public void Dispose() => _caller.Dispose();

    [Fact]
    public async Task ConnectAsync_ThrowsWithTheCallersToken()
    {
        await using BleAdapter adapter = await OpenMockAsync(_ => Task.CompletedTask);
        await _caller.CancelAsync();

        await ShouldCarryTheCallersTokenAsync(
            adapter.Central.ConnectAsync(BleAddress.NewRandomStaticAddress(), cancellationToken: _caller.Token)
        );
    }

    private async Task<OperationCanceledException> ShouldCarryTheCallersTokenAsync(Task call)
    {
        // Not Should.ThrowAsync, which replaces the exception of a cancelled task and loses its inner exception
        Exception? thrown = await Record.ExceptionAsync(() => call.WithWatchdog());
        OperationCanceledException exception = thrown
            .ShouldBeAssignableTo<OperationCanceledException>()
            .ShouldNotBeNull();
        exception.CancellationToken.ShouldBe(_caller.Token);
        return exception;
    }

    /// <summary> Opens the mock adapter with one peripheral, set up by <paramref name="host"/> </summary>
    private static Task<BleAdapter> OpenMockAsync(Func<BleAdapter, Task> host) =>
        OpenAsync(builder => builder.AddMock(options => options.AddPeripheral((peripheral, _) => host(peripheral))));

    private static async Task<BleAdapter> OpenAsync(Action<BleManagerBuilder> configure)
    {
        var manager = new BleManager(configure);
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }
}
