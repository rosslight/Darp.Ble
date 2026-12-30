using Darp.Ble.Backends;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> A backend for tests at the driver boundary, whose drivers do what the mock never does </summary>
internal sealed class TestBackend(Func<IReadOnlyList<IBleAdapterSource>> enumerate) : IBleBackend
{
    private readonly Func<IReadOnlyList<IBleAdapterSource>> _enumerate = enumerate;

    public TestBackend(IBleAdapterDriver driver)
        : this(() => [new TestAdapterSource(driver)]) { }

    public string Name => "Test";

    /// <summary> Opens an adapter on the driver </summary>
    public static async Task<BleAdapter> OpenAsync(IBleAdapterDriver driver, TimeProvider? time = null)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)), timeProvider: time);
        return await (await manager.EnumerateAdaptersAsync(token))[0].OpenAsync(token);
    }

    public Task<IReadOnlyList<IBleAdapterSource>> EnumerateAdaptersAsync(
        BleBackendContext context,
        CancellationToken cancellationToken
    ) => Task.FromResult(_enumerate());
}
