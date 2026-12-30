using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> Which of a loss and a disposal <see cref="BleAdapter.Closed"/> tells of, and when </summary>
public sealed class AdapterClosedTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ABackendThatCannotTell_CompletesItOnDisposal()
    {
        BleAdapter adapter = await OpenAsync(new TestAdapterDriver());
        adapter.Closed.IsCompleted.ShouldBeFalse();

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await adapter.Closed.WithWatchdog()).ShouldBeNull();
    }

    private static async Task<BleAdapter> OpenAsync(TestAdapterDriver driver)
    {
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }
}
