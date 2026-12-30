using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Data.AssignedNumbers;

namespace Darp.Ble.Backends;

/// <summary> The peripheral role of an adapter: accepts connections from centrals </summary>
[Experimental(Experiments.Backends)]
public interface IPeripheralDriver
{
    /// <summary> Binds the sink that receives connections. The core calls it once, when the adapter opens, before anything else </summary>
    /// <param name="sink"> The sink </param>
    void Attach(IGattServerSink sink);

    /// <summary> Adds a complete service </summary>
    /// <param name="service"> The service </param>
    /// <param name="cancellationToken"> Cancels adding </param>
    /// <returns> A task that completes once centrals can discover the service </returns>
    Task AddServiceAsync(GattServiceDefinition service, CancellationToken cancellationToken);

    /// <summary> Sets what centrals read from the GAP service, which the backend serves itself </summary>
    /// <remarks> Only with <see cref="Capabilities.SetGapIdentity"/>. The core calls it with defaults before centrals can connect, and with the complete identity on every change </remarks>
    /// <param name="deviceName"> The device name </param>
    /// <param name="appearance"> The appearance </param>
    void SetGapIdentity(string deviceName, AppearanceValues appearance);
}
