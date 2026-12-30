using Darp.Ble.Hci.Package;

namespace Darp.Ble.Hci.Transport;

/// <summary>
/// Defines the transport used to exchange HCI packets with the controller.
/// </summary>
internal interface ITransportLayer : IAsyncDisposable
{
    /// <summary>
    /// Queues an HCI packet for transmission to the controller. The packet's bytes are copied before this returns,
    /// because the host reuses its buffers, e.g. the pooled frames of ACL packets.
    /// </summary>
    /// <remarks>
    /// Returning means the transport took the packet: it sends it, or reports that it failed. Only disposing the transport
    /// drops the packets it has not sent yet, and reports nothing. It throws when it does not take the packet, e.g. because
    /// the packet cannot be encoded or the transport failed before; the host would otherwise wait for an answer that cannot
    /// come. A command then fails alone; an ACL packet cannot be left out of its link, so the host treats the transport as
    /// failed.
    /// </remarks>
    /// <param name="packet">The packet to transmit.</param>
    /// <exception cref="Exception">The transport did not take the packet. Any type; the host keeps it as the cause.</exception>
    void Enqueue(IHciPacket packet);

    /// <summary>
    /// Initializes the transport and starts forwarding incoming packets.
    /// </summary>
    /// <param name="onReceived">Invoked for each packet received from the controller.</param>
    /// <param name="onError">Invoked when the transport encounters a fatal error.</param>
    /// <param name="cancellationToken">Cancels transport initialization.</param>
    /// <returns>A task that completes when initialization finishes.</returns>
    ValueTask InitializeAsync(
        Action<HciPacket> onReceived,
        Action<Exception> onError,
        CancellationToken cancellationToken
    );
}
