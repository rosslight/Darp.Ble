using Darp.Ble.Hci;
using Darp.Ble.Hci.Transport;

namespace Darp.Ble.HciHost.Tests.Fakes;

/// <summary> Adds adapters on transports without a byte stream </summary>
internal static class FakeTransportExtensions
{
    /// <summary> Adds an adapter that gets the same transport for each opening </summary>
    public static BleManagerBuilder AddHciHost(
        this BleManagerBuilder builder,
        ITransportLayer transport,
        Action<HciHostOptions>? configure = null
    ) => builder.AddHciHost(() => transport, configure);

    /// <summary> Adds an adapter that gets a transport of its own for each opening </summary>
    public static BleManagerBuilder AddHciHost(
        this BleManagerBuilder builder,
        Func<ITransportLayer> openTransport,
        Action<HciHostOptions>? configure = null
    )
    {
        var options = new HciHostOptions();
        configure?.Invoke(options);
        var source = new HciHostAdapterSource(
            options.Name,
            (_, _, _) => ValueTask.FromResult(openTransport()),
            options.RandomAddress,
            new HciSettings { CommandTimeout = options.CommandTimeout },
            options.IncludeGattService
        );
        return builder.AddBackend(new HciHostBackend(() => [source]));
    }
}
