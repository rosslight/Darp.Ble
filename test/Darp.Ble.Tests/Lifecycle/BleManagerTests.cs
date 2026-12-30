using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> Finding, opening and disposing adapters </summary>
public sealed class BleManagerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EnumerateAdaptersAsync_ListsTheAdaptersOfAllBackendsInRegistrationOrder()
    {
        var manager = new BleManager(builder =>
            builder.AddMock(options => options.Name = "First").AddMock(options => options.Name = "Second")
        );

        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);

        adapters.Select(adapter => adapter.Name).ShouldBe(["First", "Second"]);
    }

    [Fact]
    public async Task OpenAsync_WhenTheAdapterCannotBeOpened_ThrowsWhy()
    {
        var manager = new BleManager(builder =>
            builder.AddMock(options => options.OpenFailure = BleOpenErrorKind.Disabled)
        );
        BleAdapterInfo info = (await manager.EnumerateAdaptersAsync(Token)).Single();

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token));

        exception.Kind.ShouldBe(BleOpenErrorKind.Disabled);
    }

    [Fact]
    public async Task DisposeAsync_Twice_ReleasesTheDriverOnce_AndCompletesClosedWithoutAnError()
    {
        var driver = new TestAdapterDriver();
        BleAdapter adapter = await TestBackend.OpenAsync(driver);
        adapter.Closed.IsCompleted.ShouldBeFalse();

        await adapter.DisposeAsync().AsTask().WithWatchdog();
        await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await adapter.Closed.WithWatchdog()).ShouldBeNull();
        driver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task AddBleManager_RegistersOneManagerWithTheConfiguredBackends()
    {
        await using ServiceProvider provider = new ServiceCollection()
            .AddBleManager(builder => builder.AddMock(options => options.Name = "Registered"))
            .BuildServiceProvider();
        BleManager manager = provider.GetRequiredService<BleManager>();

        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);

        provider.GetRequiredService<BleManager>().ShouldBeSameAs(manager);
        adapters.ShouldHaveSingleItem().Name.ShouldBe("Registered");
    }
}
