using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Data;

namespace Darp.Ble.Backends;

/// <summary> A central connected to the adapter's peripheral role. Belongs to its peripheral driver, which reports it through <see cref="IGattServerSink"/> </summary>
[Experimental(Experiments.Backends)]
public interface ICentralConnectionDriver : ILinkDriver
{
    /// <summary> The address of the central </summary>
    BleAddress Address { get; }

    /// <summary> The ATT MTU of the link now, at least 23; larger once the central asked for it. Readable at any time, also after the link went down </summary>
    int Mtu { get; }

    /// <summary> Sends a notification to the central, which turned them on, without an answer </summary>
    /// <remarks>
    /// The core calls it only for a characteristic the driver reported with <see cref="IGattServerSink.OnSubscriptionChanged"/>
    /// as on. When the driver reports it as off, the core cancels the notifications that still wait before the report
    /// returns. One that was just on its way to the driver still arrives, with a token that is cancelled already, and must
    /// not be sent. So a driver that answers the central's write after the report sends none behind the answer
    /// </remarks>
    /// <param name="characteristic"> The characteristic, as added </param>
    /// <param name="value"> The value; the driver takes what it needs before the task completes. At most
    /// <see cref="Mtu"/> less 3 bytes, and at most 512; the core rejects a longer one </param>
    /// <param name="cancellationToken"> Honoured while waiting to send, e.g. for buffer space; never once the backend accepted the packet </param>
    /// <returns> A task that completes once the backend accepted the notification; not when the central got it </returns>
    ValueTask NotifyAsync(
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    );
}
