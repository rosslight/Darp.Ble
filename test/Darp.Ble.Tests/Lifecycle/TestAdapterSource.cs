using Darp.Ble.Backends;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> An adapter that opens to a driver the test controls </summary>
internal sealed class TestAdapterSource(IBleAdapterDriver driver) : IBleAdapterSource
{
    private readonly IBleAdapterDriver _driver = driver;

    public string? Name => "Test adapter";

    /// <summary> Why the adapter does not open; it opens when null </summary>
    public BleOpenException? OpenFailure { get; init; }

    public Task<IBleAdapterDriver> OpenAsync(BleBackendContext context, CancellationToken cancellationToken) =>
        OpenFailure is null ? Task.FromResult(_driver) : Task.FromException<IBleAdapterDriver>(OpenFailure);
}
