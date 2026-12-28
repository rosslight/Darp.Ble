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

    /// <summary> Sends a notification to a central that turned them on, without an answer </summary>
    /// <remarks>
    /// The core calls it only for a characteristic the driver reported with <see cref="IGattServerSink.OnSubscriptionChanged"/>
    /// as on. When the driver reports it as off, the core cancels the notifications that still wait before the report
    /// returns. One that was just on its way to the driver still arrives, with a token that is cancelled already, and must
    /// not be sent. So a driver that answers the central's write after the report sends none behind the answer
    /// </remarks>
    /// <param name="central"> The connection of the central </param>
    /// <param name="characteristic"> The characteristic, as added </param>
    /// <param name="value"> The value; the driver takes what it needs before the task completes. At most the central's
    /// <see cref="ICentralConnectionDriver.Mtu"/> less 3 bytes, and at most 512; the core rejects a longer one </param>
    /// <param name="cancellationToken"> Honoured while waiting to send, e.g. for buffer space; never once the backend accepted the packet </param>
    /// <returns> A task that completes once the backend accepted the notification; not when the central got it </returns>
    ValueTask NotifyAsync(
        ICentralConnectionDriver central,
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    );

    /// <summary> Sets what centrals read from the GAP service, which the backend serves itself </summary>
    /// <remarks> Only with <see cref="Capabilities.SetGapIdentity"/>. The core calls it with defaults before centrals can connect, and with the complete identity on every change </remarks>
    /// <param name="deviceName"> The device name </param>
    /// <param name="appearance"> The appearance </param>
    void SetGapIdentity(string deviceName, AppearanceValues appearance);

    /// <summary> Ends the connection of a central </summary>
    /// <remarks>
    /// The link may still be up when this fails, so the driver goes on to report its end through
    /// <see cref="IGattServerSink.OnCentralDisconnected"/>. Unless it did, the core calls this again when the app disconnects
    /// again or the adapter closes, except for a central that connected while the adapter closed; never while an earlier call
    /// for the same central runs, nor after the adapter closed
    /// </remarks>
    /// <param name="central"> The connection reported to the sink </param>
    /// <param name="cancellationToken"> Cancels waiting for the link to go down </param>
    /// <returns> A task that completes once the link is down; it fails when the link could not be taken down, which <see cref="Connections.ConnectedCentral.DisconnectAsync"/> reports to the app </returns>
    Task DisconnectAsync(ICentralConnectionDriver central, CancellationToken cancellationToken);
}
