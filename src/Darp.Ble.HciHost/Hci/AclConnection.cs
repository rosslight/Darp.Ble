using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci;

/// <summary>
/// Represents an active ACL connection to a peer device.
/// </summary>
internal sealed class AclConnection : IDisposable
{
    private readonly CancellationTokenSource _disconnectSource = new();
    private readonly IDisposable _subscription;
    private bool _isDisposed;

    /// <summary>
    /// Initializes a new ACL connection for a link that came up; its packets are accepted from now on.
    /// </summary>
    /// <param name="device">The device that owns the connection.</param>
    /// <param name="connectionHandle">The controller-assigned connection handle.</param>
    /// <param name="address">The local device address used for the connection.</param>
    /// <param name="peerAddress">The remote peer address.</param>
    /// <param name="role">The local role on the connection.</param>
    /// <param name="parameters">The timing of the link.</param>
    /// <param name="loggerFactory">An optional logger factory.</param>
    internal AclConnection(
        HciDevice device,
        ushort connectionHandle,
        UInt48 address,
        UInt48 peerAddress,
        HciLeConnectionRole role,
        LinkParameters parameters,
        ILoggerFactory? loggerFactory
    )
    {
        Device = device;
        ConnectionHandle = connectionHandle;
        Address = address;
        PeerAddress = peerAddress;
        Role = role;
        SupervisionTimeout = parameters.SupervisionTimeout;
        Logger = loggerFactory?.CreateLogger<AclConnection>();
        DisconnectToken = _disconnectSource.Token;
        Assembler = new L2CapAssembler(connectionHandle, loggerFactory?.CreateLogger<L2CapAssembler>());
        _subscription = Assembler.Subscribe(new AclConnectionSubscription(this));
        Link = AclPacketQueue.AddLink(connectionHandle, parameters, OnStalled);
    }

    /// <summary>Gets the device that owns this connection.</summary>
    public HciDevice Device { get; }

    /// <summary>Gets the controller-assigned connection handle.</summary>
    public ushort ConnectionHandle { get; }

    /// <summary>Gets the local device address used for the connection.</summary>
    public UInt48 Address { get; }

    /// <summary>Gets the remote peer address.</summary>
    public UInt48 PeerAddress { get; }

    /// <summary>Gets the type of <see cref="PeerAddress"/>: a public and a random address with the same value are different peers.</summary>
    internal byte PeerAddressType { get; init; }

    /// <summary>Gets the local role on the connection.</summary>
    public HciLeConnectionRole Role { get; }

    /// <summary>Gets the currently effective ATT MTU for the connection.</summary>
    public ushort AttMtu { get; set; } = Constants.DefaultAttMtu;
    internal ILogger<AclConnection>? Logger { get; }

    /// <summary>Gets the local GATT server exposed through the owning device.</summary>
    public GattServer GattServer => Device.GattServer;

    /// <summary>Gets the assembler used to rebuild incoming L2CAP PDUs.</summary>
    public L2CapAssembler Assembler { get; }

    /// <summary>Gets the ACL packet queue used to send packets on this connection.</summary>
    internal AclPacketQueue AclPacketQueue => Device.Host.AclPacketQueue;

    /// <summary>Gets the link in the packet queue. Packets are addressed to it, as the handle may belong to another link later.</summary>
    internal AclPacketQueue.Link Link { get; }

    /// <summary>Gets a token that is canceled when the connection is disconnected; valid after the connection was disposed too.</summary>
    public CancellationToken DisconnectToken { get; }

    /// <summary>Gets the last disconnection reason reported by the controller, if available.</summary>
    public HciCommandStatus? LastDisconnectionReason { get; private set; }

    /// <summary>
    /// Raised when the controller completed no packet of this connection for 10 s, or longer if the interval, latency or
    /// supervision timeout of the connection is long, while another connection waits for one of its buffers. They only
    /// become free when this connection ends, so its owner should disconnect it. Raised again after the same time if
    /// nothing changed. A pause of the process does not count, unless several follow each other with no time to handle the
    /// controller's events in between. A busy process raises it later. A handler must not block or throw.
    /// </summary>
    public event EventHandler? Stalled;

    /// <summary>
    /// Raised when the controller reported the link as up again, which changes nothing about it. A central that comes back on
    /// the handle of a link whose end got lost looks the same. Raised while the event is handled; a handler must not block or throw.
    /// </summary>
    public event EventHandler? ReportedAgain;

    internal void OnReportedAgain() => ReportedAgain?.Invoke(this, EventArgs.Empty);

    /// <summary>Gets whether the link is down, which the host knows before the owners of the connection do.</summary>
    internal bool IsDown => Link.IsDown;

    /// <summary>The link is down, so nothing is sent on it any more; called under the host's lock, which guards its disconnects.</summary>
    internal void GoDown() => Link.GoDown();

    // Set by the owner on any thread, read on the thread that handles the events
    private volatile bool _isGivenUp;

    /// <summary>Gets whether the owner of the connection is done with it, see <see cref="GiveUp"/>.</summary>
    internal bool IsGivenUp => _isGivenUp;

    /// <summary>
    /// Tells that the owner of the connection is done with it; called before it asks for the disconnect. The link may still
    /// be up, but when the controller reports its peer on the same handle again, that counts as a new link.
    /// </summary>
    public void GiveUp() => _isGivenUp = true;

    internal void OnStalled() => Stalled?.Invoke(this, EventArgs.Empty);

    /// <summary>Gets how long the link lasts without a packet from the peer, as last agreed with it.</summary>
    public TimeSpan SupervisionTimeout { get; internal set; }

    internal void OnConnectionUpdateCompleteEvent(HciLeConnectionUpdateCompleteEvent hciEvent)
    {
        if (hciEvent.Status is not HciCommandStatus.Success)
            return;
        LinkParameters parameters = LinkParameters.FromUnits(
            hciEvent.ConnectionInterval,
            hciEvent.PeripheralLatency,
            hciEvent.SupervisionTimeout
        );
        SupervisionTimeout = parameters.SupervisionTimeout;
        AclPacketQueue.UpdateLink(Link, parameters);
    }

    internal void OnDisconnectEvent(HciDisconnectionCompleteEvent hciEvent)
    {
        if (hciEvent.ConnectionHandle != ConnectionHandle)
            return;
        LastDisconnectionReason = hciEvent.Reason;
        try
        {
            Logger?.LogConnectionDisconnected(hciEvent.ConnectionHandle, hciEvent.Reason);
        }
        finally
        {
            // Also when the app's logger throws: the token is cancelled before the sends that wait fail
            _disconnectSource.Cancel();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        if (!DisconnectToken.IsCancellationRequested)
            _disconnectSource.Cancel();
        _disconnectSource.Dispose();
        _subscription.Dispose();
    }

    internal HciConnectionDisconnectedException CreateDisconnectedException(
        string operation,
        Exception? innerException = null
    ) => new(ConnectionHandle, operation, LastDisconnectionReason, innerException);
}

internal sealed partial class AclConnectionSubscription(AclConnection connection)
{
    private readonly AclConnection _connection = connection;

    [MessageSink]
    private void OnAttExchangeMtuReq(AttExchangeMtuReq req)
    {
        _connection.GattServer.OnAttExchangeMtuReq(_connection, req);
    }

    [MessageSink]
    private void OnL2CapPdu(L2CapPdu pdu)
    {
        if (pdu.ChannelId is L2CapSignaling.ChannelId)
            L2CapSignaling.OnFrame(_connection, pdu.Pdu);
    }
}
