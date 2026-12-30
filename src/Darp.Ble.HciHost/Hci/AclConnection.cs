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
    private const HciCommandStatus LlResponseTimeout = (HciCommandStatus)0x22;

    private readonly CancellationTokenSource _disconnectSource = new();
    private readonly IDisposable _subscription;
    private bool _isDisposed;

    // Completes once, when the link is down; its owner is told right after, on the same thread
    private readonly TaskCompletionSource<LinkEnd> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Guards the disconnect: the app and timers ask for it
    private readonly Lock _endLock = new();

    // The disconnect that runs or ran last. One on its way is shared: the controller may refuse a second one
    private Task<DisconnectOutcome>? _disconnect;

    // Only written and read while an event is handled: whether the controller accepted a disconnect because the link stalled
    private bool _isEndingForStall;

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

    /// <summary>Gets how long the link lasts without a packet from the peer, as last agreed with it.</summary>
    public TimeSpan SupervisionTimeout { get; internal set; }

    /// <summary> How long the end of the link may take: a peer that does not acknowledge the request lets it end only after its supervision timeout </summary>
    private TimeSpan DisconnectTimeout => SupervisionTimeout + Device.Settings.CommandTimeout;

    /// <summary> Told once on the read loop, or with the end of the session, why the link ended; set by its owner when the link came up </summary>
    internal Action<LinkEnd>? OnEnded { private get; set; }

    /// <summary> Whether someone wants the link; the host takes the others down </summary>
    internal bool HasOwner => OnEnded is not null;

    /// <summary> Completes once the link is down </summary>
    internal Task<LinkEnd> Ended => _ended.Task;

    /// <summary>
    /// Raised when the controller completed no packet of this connection for 10 s, or longer if the interval, latency or
    /// supervision timeout of the connection is long, while another connection waits for one of its buffers. They only
    /// become free when this connection ends, so its owner should disconnect it. Raised again after the same time if
    /// nothing changed. A pause of the process does not count, unless several follow each other with no time to handle the
    /// controller's events in between. A busy process raises it later. A handler must not block or throw.
    /// </summary>
    public event EventHandler? Stalled;

    /// <summary>Gets whether the link is down, which the host knows before the owners of the connection do.</summary>
    internal bool IsDown => Link.IsDown;

    /// <summary>The link is down, so nothing is sent on it any more; called under the host's lock, which guards its disconnects.</summary>
    internal void GoDown() => Link.GoDown();

    internal void OnStalled() => Stalled?.Invoke(this, EventArgs.Empty);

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

    /// <summary> The link is down; only the host calls this, once </summary>
    internal void End(LinkEnd end)
    {
        LastDisconnectionReason = end.Reason;
        // Controllers differ in what they report when the peer never acknowledges the disconnect: 0x16 or 0x22. With any other
        // reason the link ended by itself first
        bool isEndedByHost = end.Reason is HciCommandStatus.ConnectionTerminatedByLocalHost or LlResponseTimeout;
        if (_isEndingForStall && isEndedByHost)
            end = end with { IsStalled = true };
        _ended.TrySetResult(end);
        try
        {
            OnEnded?.Invoke(end);
        }
        finally
        {
            // The token is cancelled before the sends that wait fail, whatever the owner throws
            _disconnectSource.Cancel();
        }
    }

    /// <summary> Takes the link down and waits until it is. Whoever asks meanwhile shares the same try; after one that failed, the next starts another </summary>
    /// <param name="isStalled"> Whether the reason is that the link blocks others </param>
    internal Task<DisconnectOutcome> DisconnectAsync(bool isStalled = false)
    {
        lock (_endLock)
        {
            if (_disconnect is null or { IsCompleted: true })
            {
                // Before the try: the owner learns from the outcome that the link stays up, and may let go of it then
                bool hasOwner = HasOwner;
                // Off the lock: sending runs the app's logger
                _disconnect = Task.Run(() => DisconnectCoreAsync(isStalled));
                // Only once the try is over, as closing the adapter in answer to the log has to start another one
                if (!hasOwner)
                {
                    _ = _disconnect.ContinueWith(
                        LogIfStaysUp,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnRanToCompletion,
                        TaskScheduler.Default
                    );
                }
            }
            return _disconnect;
        }
    }

    private void LogIfStaysUp(Task<DisconnectOutcome> disconnecting)
    {
        DisconnectOutcome outcome = disconnecting.Result;
        if (outcome.Result is DisconnectResult.Down)
            return;
        string reason =
            outcome.Result is DisconnectResult.Refused ? $"{outcome.Status}" : "the controller did not report its end";
        Logger?.LogUnownedLinkStaysUp(ConnectionHandle, reason);
    }

    private async Task<DisconnectOutcome> DisconnectCoreAsync(bool isStalled)
    {
        var command = new HciDisconnectCommand
        {
            ConnectionHandle = ConnectionHandle,
            Reason = HciCommandStatus.RemoteUserTerminatedConnection,
        };
        Task<CommandOutcome> sending = Device.Host.SendCommandAsync(
            command,
            link: this,
            read: null,
            onAnswered: outcome => OnDisconnectAnswered(outcome, isStalled),
            // The end of the link withdraws a command that still waits: nobody needs it, so it must not end the session
            DisconnectToken
        );
        // The link may also end before the answer to a command that was sent
        await Task.WhenAny(Ended, sending).ConfigureAwait(false);
        if (!Ended.IsCompleted)
        {
            CommandOutcome outcome = await sending.ConfigureAwait(false);
            if (outcome.Result is CommandResult.Refused && !Ended.IsCompleted)
                return new DisconnectOutcome(DisconnectResult.Refused, outcome.Status);
        }
        // Accepted, or the link or the session ended before that, which ends the link too
        try
        {
            await Ended.WaitAsync(DisconnectTimeout, Device.TimeProvider).ConfigureAwait(false);
            return new DisconnectOutcome(DisconnectResult.Down);
        }
        catch (TimeoutException)
        {
            return new DisconnectOutcome(DisconnectResult.NotReported);
        }
    }

    /// <summary> On the read loop, so the end of the link is still to come, and no later link can have its handle yet </summary>
    private void OnDisconnectAnswered(CommandOutcome outcome, bool isStalled)
    {
        if (outcome.IsRefusedWith(HciCommandStatus.UnknownConnectionIdentifier))
        {
            // The controller has no such link any more, so the report of its end is missing or on its way
            Device.Host.EndLink(this, new LinkEnd(HciCommandStatus.UnknownConnectionIdentifier));
            Logger?.LogUnknownLink(ConnectionHandle);
        }
        else if (outcome.IsAccepted && isStalled)
        {
            _isEndingForStall = true;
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
