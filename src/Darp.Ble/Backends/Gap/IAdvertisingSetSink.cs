using System.Diagnostics.CodeAnalysis;

namespace Darp.Ble.Backends;

/// <summary> Receives what happens to one run of an advertising set, i.e. from a start to its end, without the core asking. Called on the driver's thread; the core returns at once </summary>
[Experimental(Experiments.Backends)]
public interface IAdvertisingSetSink
{
    /// <summary> A central connected through the set in this run, which ended with it </summary>
    /// <remarks> May come late: once the set started again, it does not end the new run. While the core restarts the set to change its parameters, it still stops the set </remarks>
    /// <param name="central"> The connection, as reported to the peripheral role's <see cref="IGattServerSink.OnCentralConnected"/> before this call </param>
    void OnStoppedByConnection(ICentralConnectionDriver central);

    /// <summary> The backend ended this run because of an error, e.g. the radio turned off; it stays stopped until it is started again </summary>
    /// <remarks> May come late, as for <see cref="OnStoppedByConnection"/> </remarks>
    /// <param name="error"> Why the set stopped </param>
    void OnFailed(BleException error);
}
