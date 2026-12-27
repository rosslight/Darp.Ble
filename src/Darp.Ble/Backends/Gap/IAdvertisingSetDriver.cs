using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Data;
using Darp.Ble.Gap;

namespace Darp.Ble.Backends;

/// <summary> One advertising set. The core serializes the calls of a set and only changes parameters and address while it is stopped </summary>
/// <remarks>
/// A change that fails must leave the set as it was, also while it advertises. As long as it is unknown what the set would advertise with, starting it must fail.
/// Disposing it removes the set; the core first stops a set that advertises, and disposes it also when that failed. A failure to stop or remove a disposed set is only logged
/// </remarks>
[Experimental(Experiments.Backends)]
public interface IAdvertisingSetDriver : IAsyncDisposable
{
    /// <summary> The address the set advertises with </summary>
    BleAddress RandomAddress { get; }

    /// <summary> Starts advertising </summary>
    /// <remarks> When the driver reports the end of this run before the set is on air, it must not go on air any more: the core counts it as stopped </remarks>
    /// <param name="sink"> Receives what happens to this run without the core asking; a new run gets a new sink </param>
    /// <param name="cancellationToken"> Cancels starting </param>
    /// <returns> A task that completes once the set advertises </returns>
    Task StartAsync(IAdvertisingSetSink sink, CancellationToken cancellationToken);

    /// <summary> Stops advertising. Must also succeed when the set does not advertise </summary>
    /// <remarks> The core also calls it after a start or stop that failed, before the next operation that depends on whether the set advertises </remarks>
    /// <param name="cancellationToken"> Cancels stopping </param>
    /// <returns> A task that completes once the set stopped </returns>
    Task StopAsync(CancellationToken cancellationToken);

    /// <summary> Changes the parameters of the stopped set </summary>
    /// <param name="parameters"> The validated parameters </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the parameters apply </returns>
    Task SetParametersAsync(AdvertisingParameters parameters, CancellationToken cancellationToken);

    /// <summary> Changes the advertising data </summary>
    /// <param name="data"> The new data </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the data apply </returns>
    Task SetDataAsync(AdvertisingData data, CancellationToken cancellationToken);

    /// <summary> Changes the scan response data </summary>
    /// <param name="data"> The new data </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the data apply </returns>
    Task SetScanResponseDataAsync(AdvertisingData data, CancellationToken cancellationToken);

    /// <summary> Changes the address of the stopped set; only called when the adapter can set random addresses </summary>
    /// <param name="address"> The new address </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the address applies </returns>
    Task SetRandomAddressAsync(BleAddress address, CancellationToken cancellationToken);
}
