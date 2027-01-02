using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Gap;

namespace Darp.Ble.Backends;

/// <summary> The advertising of an adapter </summary>
[Experimental(Experiments.Backends)]
public interface IBroadcasterDriver
{
    /// <summary> Creates a stopped advertising set </summary>
    /// <remarks> When it fails, the driver removes what it created and throws why creating failed, also when removing fails too </remarks>
    /// <param name="parameters"> The validated parameters; the driver rounds the intervals to the controller's units </param>
    /// <param name="data"> The advertising data; at most 31 bytes for a legacy type </param>
    /// <param name="scanResponseData"> The scan response data, if the set has one; at most 31 bytes for a legacy type </param>
    /// <param name="sink"> Receives what happens to the set without the core asking </param>
    /// <param name="cancellationToken"> Cancels creating </param>
    /// <returns> The set; the core owns it and disposes it once </returns>
    Task<IAdvertisingSetDriver> CreateAdvertisingSetAsync(
        AdvertisingParameters parameters,
        AdvertisingData data,
        AdvertisingData? scanResponseData,
        IAdvertisingSetSink sink,
        CancellationToken cancellationToken
    );
}
