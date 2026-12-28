using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Data;

namespace Darp.Ble.Backends;

/// <summary> The driver of an opened adapter. The core wraps it in a <see cref="BleAdapter"/> and disposes it once </summary>
/// <remarks>
/// Disposing it releases everything it can, also when a part of it fails. The core only logs the failure, as the adapter is closed for the app either way.
/// The core ended every connection before, but handlers of the app may still run: a request of a central may be answered after the disposal. The answer reaches nobody then, and failing to send it is not an error of the driver: it may log it
/// </remarks>
[Experimental(Experiments.Backends)]
public interface IBleAdapterDriver : IAsyncDisposable
{
    /// <summary> Completes with the reason when the adapter is lost, e.g. unplugged; null when the backend cannot tell </summary>
    /// <remarks>
    /// By then every connection was reported as ended and every scan and set as failed. A call that still runs or comes
    /// later fails. The core disposes the driver all the same, and does not look at this any more once it does
    /// </remarks>
#pragma warning disable RCS1210 // Null says something else than a completed task
    Task<BleException>? Failed => null;
#pragma warning restore RCS1210

    /// <summary> Why the adapter is lost, from the moment the backend knows it; <see cref="Failed"/> may complete later </summary>
    /// <remarks> The core reads it when the app disposes the adapter, to tell a loss that came right before </remarks>
    BleException? Loss => Failed is { IsCompletedSuccessfully: true } failed ? failed.Result : null;

    /// <summary> The features beyond the roles, e.g. <see cref="Capabilities.SetRandomAddress"/>; the core adds the roles of the role drivers </summary>
    Capabilities Features { get; }

    /// <summary> The observer role, or null if the adapter cannot scan </summary>
    IObserverDriver? Observer { get; }

    /// <summary> The broadcaster role, or null if the adapter cannot advertise </summary>
    IBroadcasterDriver? Broadcaster { get; }

    /// <summary> The central role, or null if the adapter cannot connect to peripherals; it needs the observer role </summary>
    ICentralDriver? Central { get; }

    /// <summary> The peripheral role, or null if centrals cannot connect to the adapter; it needs the broadcaster role </summary>
    IPeripheralDriver? Peripheral { get; }

    /// <summary> The adapter's own random address </summary>
    BleAddress RandomAddress { get; }

    /// <summary> Changes the adapter's own random address; only called with <see cref="Capabilities.SetRandomAddress"/> </summary>
    /// <param name="address"> The new address </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the address applies </returns>
    Task SetRandomAddressAsync(BleAddress address, CancellationToken cancellationToken);
}
