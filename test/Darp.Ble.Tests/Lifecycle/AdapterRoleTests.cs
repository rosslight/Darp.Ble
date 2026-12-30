using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

public sealed class AdapterRoleTests
{
    [Fact]
    public async Task ARoleTheAdapterDoesNotHave_ThrowsNotSupportedException()
    {
        await using BleAdapter adapter = await TestBackend.OpenAsync(new TestAdapterDriver());

        adapter.Capabilities.ShouldBe(Capabilities.None);
        Should.Throw<NotSupportedException>(() => adapter.Observer);
        Should.Throw<NotSupportedException>(() => adapter.Broadcaster);
        Should.Throw<NotSupportedException>(() => adapter.Central);
        Should.Throw<NotSupportedException>(() => adapter.Peripheral);
    }
}
