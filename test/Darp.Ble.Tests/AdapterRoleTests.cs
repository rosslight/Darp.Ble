using Darp.Ble.Tests.Lifecycle;
using Shouldly;

namespace Darp.Ble.Tests;

public sealed class AdapterRoleTests
{
    [Fact]
    public async Task ARoleTheAdapterDoesNotHave_ThrowsNotSupportedException()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(new TestAdapterDriver())));
        await using BleAdapter adapter = await (await manager.EnumerateAdaptersAsync(token))[0].OpenAsync(token);

        adapter.Capabilities.ShouldBe(Capabilities.None);
        Should.Throw<NotSupportedException>(() => adapter.Observer);
        Should.Throw<NotSupportedException>(() => adapter.Broadcaster);
        Should.Throw<NotSupportedException>(() => adapter.Central);
        Should.Throw<NotSupportedException>(() => adapter.Peripheral);
    }
}
