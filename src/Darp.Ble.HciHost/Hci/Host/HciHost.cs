using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;
using Darp.Ble.Hci.AssignedNumbers;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.Hci.Transport;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci.Host;

/// <summary> Provides why nothing can be exchanged with the controller any more. </summary>
internal sealed class HciTransportFailedEventArgs(Exception exception) : EventArgs
{
    /// <summary> The fatal exception of the transport, or one for a controller that reported a hardware error. </summary>
    public Exception Exception { get; } = exception;
}

/// <summary>
/// The <see cref="HciHost"/> is responsible for all host-related commands.
/// </summary>
internal sealed partial class HciHost : IMessageSource, IDisposable
{
    private readonly MessageSinks _sinks = new();
    private readonly ITransportLayer _transportLayer;
    private readonly ILogger<HciHost>? _logger;

    // Set once by ResetAsync, as it needs the controller's buffer sizes
    private AclPacketQueue? _leAclPacketQueue;

    // Links come up only once the controller is set up; what is reported of one before that is of one from before the reset.
    // Only the setup writes it, before any command that leads to a link
    private volatile bool _isSetUp;

    // Packets before the reset are ignored. Only the transport's thread uses it, and sets it with the answer to the
    // reset, so that nothing the controller sends right behind that answer is lost
    private bool _isResetDone;

    private readonly TaskCompletionSource<Exception> _over = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The end of a session that nothing went wrong in
    private readonly ObjectDisposedException _disposed = new(nameof(HciDevice));

    // Whether the one setup started
    private int _isSetUpStarted;

    /// <summary>Initializes the host of a device.</summary>
    /// <param name="hciDevice">The owning HCI device.</param>
    /// <param name="transportLayer">The transport used to exchange packets with the controller.</param>
    /// <param name="logger">An optional logger.</param>
    public HciHost(HciDevice hciDevice, ITransportLayer transportLayer, ILogger<HciHost>? logger)
    {
        Device = hciDevice;
        _transportLayer = transportLayer;
        _logger = logger;
        Session = new HciSession(OnSessionOver);
        Commands = new CommandChannel(
            transportLayer,
            hciDevice.TimeProvider,
            hciDevice.Settings.CommandTimeout,
            Session
        );
    }

    /// <summary> Orders the packets and the end of the session </summary>
    internal HciSession Session { get; }

    /// <summary> The way of every command </summary>
    internal CommandChannel Commands { get; }

    /// <summary> Completes with the reason once the session is over and everyone it had something for was told </summary>
    internal Task<Exception> Over => _over.Task;

    /// <summary>Raised once when the transport encounters a fatal failure or the controller behind it reports a hardware error.</summary>
    public event EventHandler<HciTransportFailedEventArgs>? TransportFailed;

    /// <summary>Gets the owning HCI device.</summary>
    public HciDevice Device { get; }

    /// <summary>Gets the ACL packet queue created during initialization.</summary>
    internal AclPacketQueue AclPacketQueue =>
        _leAclPacketQueue ?? throw new InvalidOperationException("Not initialized yet");

    /// <summary>Resets the controller and applies the required host configuration.</summary>
    /// <param name="token">Cancels initialization while waiting for controller responses.</param>
    /// <returns>A task that completes when the host is ready for use.</returns>
    /// <exception cref="HciCommandFailedException">The controller rejected a command the host depends on.</exception>
    public async Task ResetAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Device.IsDisposed, this);
        // What the controller did before is unknown, so another setup needs a new host
        if (Interlocked.Exchange(ref _isSetUpStarted, 1) != 0)
            throw new InvalidOperationException("The host was set up already");
        await _transportLayer.InitializeAsync(OnReceivedPacket, OnTransportFailed, token).ConfigureAwait(false);
        Activity? activity = Logging.StartInitializeHciHostActivity();
        try
        {
            // Reset the controller
            await QueryCommandCompletionAsync<HciResetCommand, HciResetResult>(default, token).ConfigureAwait(false);

            // Read information about the controller
            await RunOptionalCommandAsync<HciReadLocalSupportedCommandsCommand, HciReadLocalSupportedCommandsResult>(
                    default,
                    token
                )
                .ConfigureAwait(false);
            await RunOptionalCommandAsync<
                HciLeReadLocalSupportedFeaturesCommand,
                HciLeReadLocalSupportedFeaturesResult
            >(default, token)
                .ConfigureAwait(false);
            HciReadLocalVersionInformationResult version = await QueryCommandCompletionAsync<
                HciReadLocalVersionInformationCommand,
                HciReadLocalVersionInformationResult
            >(default, token)
                .ConfigureAwait(false);
            if (version.HciVersion < CoreVersion.BluetoothCoreSpecification42)
            {
                throw new NotSupportedException(
                    $"Controller version {version.HciVersion} is not supported. Minimum required version is 4.2"
                );
            }

            await RunOptionalCommandAsync<HciReadLocalSupportedFeaturesCommand, HciReadLocalSupportedFeaturesResult>(
                    default,
                    token
                )
                .ConfigureAwait(false);

            await QueryCommandCompletionAsync<HciSetEventMaskCommand, HciSetEventMaskResult>(
                    new HciSetEventMaskCommand((EventMask)0x3dbff807bffb9fff),
                    token
                )
                .ConfigureAwait(false);
            // Without LE Remote Connection Parameter Request (bit 5): this host does not answer it, and while it is
            // masked the controller answers the peer's request itself (Core Vol 6 Part B 5.1.7)
            await QueryCommandCompletionAsync<HciLeSetEventMaskCommand, HciLeSetEventMaskResult>(
                    new HciLeSetEventMaskCommand((LeEventMask)0x00000007fff7ffdf),
                    token
                )
                .ConfigureAwait(false);
            (ushort aclPacketLength, int aclPacketCount) = await ReadAclBufferSizeAsync(token).ConfigureAwait(false);
            // Not every controller has the LE data packet length extension; links work without it, only slower
            await RunOptionalCommandAsync<
                HciLeReadSuggestedDefaultDataLengthCommand,
                HciLeReadSuggestedDefaultDataLengthResult
            >(default, token)
                .ConfigureAwait(false);
            await RunOptionalCommandAsync<
                HciLeWriteSuggestedDefaultDataLengthCommand,
                HciLeWriteSuggestedDefaultDataLengthResult
            >(
                    new HciLeWriteSuggestedDefaultDataLengthCommand
                    {
                        SuggestedMaxTxOctets = 251,
                        SuggestedMaxTxTime = 2120,
                    },
                    token
                )
                .ConfigureAwait(false);
            _leAclPacketQueue = new AclPacketQueue(
                _transportLayer,
                aclPacketLength,
                aclPacketCount,
                Device.TimeProvider,
                OnTransportFailed
            );
            _isSetUp = true;
        }
        catch (Exception e)
        {
            activity?.AddException(e);
            activity?.SetStatus(ActivityStatusCode.Error, e.Message);
            throw;
        }
        finally
        {
            activity?.Dispose();
        }
    }

    /// <summary> Reads the length and number of the ACL packets the controller can buffer for LE links </summary>
    private async Task<(ushort PacketLength, int PacketCount)> ReadAclBufferSizeAsync(CancellationToken token)
    {
        var le = await QueryCommandCompletionAsync<HciLeReadBufferSizeCommandV1, HciLeReadBufferSizeResultV1>(
                default,
                token
            )
            .ConfigureAwait(false);
        if (le is { LeAclDataPacketLength: > 0, TotalNumLeAclDataPackets: > 0 })
            return (le.LeAclDataPacketLength, le.TotalNumLeAclDataPackets);
        // Zero: LE links share the BR/EDR buffers (Core Vol 4 Part E 7.8.2)
        var shared = await QueryCommandCompletionAsync<HciReadBufferSizeCommand, HciReadBufferSizeResult>(
                default,
                token
            )
            .ConfigureAwait(false);
        if (shared is { AclDataPacketLength: > 0, TotalNumAclDataPackets: > 0 })
            return (shared.AclDataPacketLength, shared.TotalNumAclDataPackets);
        throw new HciException("The controller has no buffers for ACL data");
    }

    /// <summary> Runs a setup command nothing depends on, so the controller may reject it; its answer is in the log </summary>
    private async Task RunOptionalCommandAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResponse
    >(TCommand command, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TResponse : unmanaged, ICommandStatusResult, IBinaryReadable<TResponse>
    {
        try
        {
            await QueryCommandCompletionAsync<TCommand, TResponse>(command, cancellationToken).ConfigureAwait(false);
        }
        catch (HciCommandFailedException)
        {
            // Whatever the reason, the setup goes on without it
        }
    }

    /// <summary> Sends a command the controller answers once it is done </summary>
    /// <param name="command"> The command </param>
    /// <param name="onAnswered"> See <see cref="CommandChannel.SendAsync"/> </param>
    /// <param name="cancellationToken"> Withdraws the command until it is sent </param>
    /// <returns> What became of it, and the answer if it was accepted or refused in full </returns>
    internal async Task<(CommandOutcome Outcome, TAnswer? Answer)> RunCommandAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TAnswer
    >(TCommand command, Action<CommandOutcome>? onAnswered, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TAnswer : ICommandStatusResult, IBinaryReadable<TAnswer>
    {
        TAnswer? answer = default;
        CommandOutcome outcome = await SendCommandAsync(
                command,
                link: null,
                parameters =>
                {
                    if (!TAnswer.TryReadLittleEndian(parameters, out TAnswer? read))
                        return null;
                    answer = read;
                    return read.Status;
                },
                onAnswered,
                cancellationToken
            )
            .ConfigureAwait(false);
        return (outcome, answer);
    }

    /// <summary> Sends a command and traces it </summary>
    internal async Task<CommandOutcome> SendCommandAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand
    >(
        TCommand command,
        AclConnection? link,
        ReadAnswer? read,
        Action<CommandOutcome>? onAnswered,
        CancellationToken cancellationToken
    )
        where TCommand : IHciCommand
    {
        using Activity? activity = Logging.StartCommandResponseActivity(command, Device.Address);
        // Only log the time until its turn if it has to wait
        using Activity? waiting = Commands.IsFree
            ? null
            : Logging.StartEnqueueCommandActivity(TCommand.OpCode, Device.Address);
        CommandOutcome outcome = await Commands
            .SendAsync(
                new HciCommandPacket<TCommand>(command),
                link,
                read,
                onAnswered,
                packet =>
                {
                    waiting?.Dispose();
                    LogCommandHostToController(packet);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        if (activity is not null)
        {
            // Without an answer there is no status
            if (outcome.Result is CommandResult.Accepted or CommandResult.Refused)
                activity.SetTag("Response.Status", outcome.Status);
            if (!outcome.IsAccepted)
            {
                Exception failure = outcome.ToException(cancellationToken);
                activity.AddException(failure);
                activity.SetStatus(ActivityStatusCode.Error, failure.Message);
            }
        }
        return outcome;
    }

    /// <summary> For the setup, which fails as a whole: sends a command and throws unless the controller accepts it </summary>
    /// <param name="command"> The command to be sent </param>
    /// <param name="cancellationToken"> The cancellation token to cancel the operation </param>
    /// <typeparam name="TCommand"> The type of the command </typeparam>
    /// <typeparam name="TResponse"> The type of the parameters of the response packet </typeparam>
    /// <returns> The parameters of the response packet, of a command the controller accepted </returns>
    public async Task<TResponse> QueryCommandCompletionAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResponse
    >(TCommand command, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TResponse : ICommandStatusResult, IBinaryReadable<TResponse>
    {
        (CommandOutcome outcome, TResponse? answer) = await RunCommandAsync<TCommand, TResponse>(
                command,
                onAnswered: null,
                cancellationToken
            )
            .ConfigureAwait(false);
        return outcome.IsAccepted && answer is not null ? answer : throw outcome.ToException(cancellationToken);
    }

    /// <summary>
    /// Handles an answer in the order it arrived: whoever sent the command acts on it before the next packet is looked at
    /// </summary>
    private void OnAnswer<T>(
        in T answer,
        HciOpCode opCode,
        byte numHciCommandPackets,
        HciCommandStatus? status,
        ReadOnlySpan<byte> parameters,
        ReadOnlyMemory<byte> packetPayloadBytes
    )
        where T : IHciEvent<T>
    {
        if (opCode is HciOpCode.HCI_Reset)
            _isResetDone = true;
        // Before the log: a failing one must not hide what the controller did
        bool isExpected = Commands.OnAnswer(opCode, numHciCommandPackets, status, parameters);
        // An answer that cannot be read ended the session, and everyone is told of that before the log
        if (Session.Failure is not null)
            Session.StopReceiving();
        LogEventPacketControllerToHost(answer, packetPayloadBytes);
        // Without an opcode it only reports room
        if (!isExpected && opCode is not HciOpCode.None)
            _logger?.LogUnexpectedCommandAnswer(opCode);
    }

    /// <summary> Whether the host still has the link; the handle may belong to a later link by now </summary>
    private bool IsKnown(AclConnection link) =>
        Device.TryGetConnection(link.ConnectionHandle, out AclConnection? current) && current == link;

    /// <summary>
    /// A link came up, or an attempt to connect failed. A link that comes up is always a new one: when the host still has
    /// one on the handle, the report of its end is missing, and it ends here. A role that wants the link takes it while it
    /// hears of it; one that nobody took is taken down, or its peer could not be connected again
    /// </summary>
    private void OnConnectionComplete(
        HciLeEnhancedConnectionCompleteV1Event evt,
        ReadOnlyMemory<byte> packetPayloadBytes
    )
    {
        bool isUp = evt.Status is HciCommandStatus.Success;
        AclConnection? known = null;
        if (isUp && Device.TryGetConnection(evt.ConnectionHandle, out known))
            EndLink(known, new LinkEnd(HciCommandStatus.UnknownConnectionIdentifier));
        Device.OnHciLeEnhancedConnectionCompleteV1EventPacket(evt);
        PublishMessage(evt);
        AclConnection? unowned = null;
        if (isUp && Device.TryGetConnection(evt.ConnectionHandle, out AclConnection? link) && !link.HasOwner)
            unowned = link;
        _ = unowned?.DisconnectAsync();
        LogEventPacketControllerToHost(evt, packetPayloadBytes);
        if (known is not null)
            _logger?.LogLinkEndMissed(evt.ConnectionHandle);
        if (unowned is not null)
            _logger?.LogUnownedLink(evt.ConnectionHandle);
    }

    /// <summary> Waits until the links without an owner are down, as they would stay up once the transport is closed. One that stayed up gets one more try </summary>
    internal async Task EndUnownedLinksAsync()
    {
        HashSet<AclConnection> tried = [];
        while (true)
        {
            // Another one may come up meanwhile
            AclConnection[] links = [.. Device.Connections.Where(link => !link.HasOwner && tried.Add(link))];
            if (links.Length == 0)
                return;
            await Task.WhenAll(links.Select(link => link.DisconnectAsync())).ConfigureAwait(false);
        }
    }

    private void OnDisconnectionComplete(HciDisconnectionCompleteEvent evt, ReadOnlyMemory<byte> packetPayloadBytes)
    {
        // With another status the link is still up, and one the host does not have cannot end
        if (
            evt.Status is HciCommandStatus.Success
            && Device.TryGetConnection(evt.ConnectionHandle, out AclConnection? link)
        )
        {
            EndLink(link, new LinkEnd(evt.Reason));
        }
        LogEventPacketControllerToHost(evt, packetPayloadBytes);
    }

    /// <summary> The one place a link ends while the session goes on; always on the read loop </summary>
    /// <remarks>
    /// State first: nothing goes out on it any more. Then its owner learns why it ended, then what waits on it fails, and
    /// the log comes last, so the app's logger never runs between the state and those who depend on it
    /// </remarks>
    internal void EndLink(AclConnection link, LinkEnd end)
    {
        if (!IsKnown(link))
            return;
        lock (Session.Lock)
            link.GoDown();
        try
        {
            link.End(end);
        }
        finally
        {
            // Also when its owner throws: the other links need the buffers of this one
            Device.RemoveConnection(link.ConnectionHandle, end.Reason);
        }
        if (end.Reason is { } reason)
            link.Logger?.LogConnectionDisconnected(link.ConnectionHandle, reason);
    }

    private void OnReceivedPacket(HciPacket packet)
    {
        if (!Session.TryStartReceiving())
            return;
        try
        {
            HandlePacket(packet);
        }
        finally
        {
            Session.StopReceiving();
        }
    }

    private void HandlePacket(HciPacket packet)
    {
        switch (packet)
        {
            case { PacketType: HciPacketType.HciEvent }
                when HciPacketEvent.TryReadLittleEndian(packet.Pdu, out HciPacketEvent x):
                OnReceivedHciEventPacket(x);
                break;
            case { PacketType: HciPacketType.HciAclData }
                when HciAclPacket.TryReadLittleEndian(packet.Pdu, out HciAclPacket x):
                if (!_isResetDone)
                {
                    using (_logger?.ForContext("PacketPayload", x.DataBytes.ToArray()))
                    {
                        _logger?.LogAttPacketTransmissionWarning(
                            "Controller",
                            "Host",
                            "UNKNOWN",
                            x.ConnectionHandle,
                            "ignored because the host was not reset yet!"
                        );
                    }
                    break;
                }
                if (!Device.TryGetConnection(x.ConnectionHandle, out AclConnection? connection))
                {
                    // A link's connection event comes before its data and its end after it
                    _logger?.LogAclPacketWithoutConnection(x.ConnectionHandle);
                    break;
                }
                connection.Assembler.OnAclPacket(x);
                break;
            default:
                using (_logger?.ForContext("PacketPayload", packet.Pdu.ToArray()))
                {
                    _logger?.LogUnknownPacketType(packet.PacketType);
                }
                break;
        }
    }

    /// <summary>
    /// The transport failed or refused an ACL packet, after which no link works any more. Or the controller reported a
    /// hardware error: it lost its links and does nothing until a reset, so nothing gets through either
    /// </summary>
    private void OnTransportFailed(Exception exception)
    {
        Session.Fail(exception);
        Session.Settle();
    }

    /// <summary> Settles everyone the session had something for. Never runs while a packet is handled, and nothing is handled afterwards </summary>
    /// <remarks>
    /// State first: every link is down, so nothing goes out any more, whoever is told. Then the owners, each on its own, so
    /// one that throws takes nothing from the others. Then what waits fails, so whoever sees that finds the owners told.
    /// The log comes last
    /// </remarks>
    private void OnSessionOver(Exception failure)
    {
        lock (Session.Lock)
        {
            foreach (AclConnection link in Device.Connections)
                link.GoDown();
        }
        List<Exception> failures = [];
        var args = new HciTransportFailedEventArgs(failure);
        foreach (EventHandler<HciTransportFailedEventArgs> owner in Delegate.EnumerateInvocationList(TransportFailed))
            Tell(() => owner(this, args));
        foreach (AclConnection link in Device.Connections)
            Tell(() => link.End(new LinkEnd(Reason: null, failure)));
        Tell(() => _leAclPacketQueue?.Close(failure));
        Tell(() => Commands.End(failure));
        // After their waiting data failed, which happens for all links at once
        Tell(Device.RemoveAllConnections);
        _over.TrySetResult(failure);
        // An opening that fails tells the reason itself, and closing the adapter is no loss
        if (_isSetUp && failure != _disposed)
            _logger?.LogControllerLost(failure);
        foreach (Exception e in failures)
            _logger?.LogTransportFailureNotHandled(e);

        void Tell(Action end)
        {
            try
            {
                end();
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }
    }

    /// <summary> Whether the event is about a link: before the setup is over, there is none </summary>
    private static bool IsOfALink(HciPacketEvent packet) =>
        packet.EventCode
            is HciEventCode.HCI_LE_Meta
                or HciEventCode.HCI_Disconnection_Complete
                or HciEventCode.HCI_Number_Of_Completed_Packets;

    /// <summary> Whether the event answers the reset, also when the controller refuses it with a Command Status </summary>
    private static bool IsAnswerToReset(HciPacketEvent packet) =>
        packet.EventCode switch
        {
            HciEventCode.HCI_Command_Complete => HciCommandCompleteEvent.TryReadLittleEndian(
                packet.DataBytes.Span,
                out var complete
            )
                && complete.CommandOpCode is HciOpCode.HCI_Reset,
            HciEventCode.HCI_Command_Status => HciCommandStatusEvent.TryReadLittleEndian(
                packet.DataBytes.Span,
                out var status
            )
                && status.CommandOpCode is HciOpCode.HCI_Reset,
            _ => false,
        };

    private void OnReceivedHciEventPacket(HciPacketEvent packet)
    {
        if ((!_isResetDone && !IsAnswerToReset(packet)) || (!_isSetUp && IsOfALink(packet)))
        {
            using (_logger?.ForContext("PacketPayload", packet.DataBytes.ToArray()))
            {
                _logger?.LogPacketTransmissionWarning(
                    "Controller",
                    "Host",
                    $"{packet.EventCode.ToString().ToUpperInvariant()}_EVENT",
                    "ignored because the host was not set up yet!"
                );
            }
            return;
        }
        switch (packet.EventCode)
        {
            case HciEventCode.HCI_Command_Complete
                when HciCommandCompleteEvent.TryReadLittleEndian(packet.DataBytes.Span, out var evt):
                OnAnswer(
                    evt,
                    evt.CommandOpCode,
                    evt.NumHciCommandPackets,
                    status: null,
                    evt.ReturnParameters.Span,
                    packet.DataBytes
                );
                break;
            case HciEventCode.HCI_Disconnection_Complete
                when HciDisconnectionCompleteEvent.TryReadLittleEndian(packet.DataBytes.Span, out var evt):
                OnDisconnectionComplete(evt, packet.DataBytes);
                break;
            case HciEventCode.HCI_Command_Status
                when HciCommandStatusEvent.TryReadLittleEndian(packet.DataBytes.Span, out var evt):
                OnAnswer(evt, evt.CommandOpCode, evt.NumHciCommandPackets, evt.Status, [], packet.DataBytes);
                break;
            case HciEventCode.HCI_Hardware_Error
                when HciHardwareErrorEvent.TryReadLittleEndian(packet.DataBytes.Span, out var evt):
                OnTransportFailed(new HciHardwareErrorException(evt.HardwareCode));
                PublishMessage(evt);
                // Everyone is told before the log
                Session.StopReceiving();
                LogEventPacketControllerToHost(evt, packet.DataBytes);
                _logger?.LogHardwareError(evt.HardwareCode);
                break;
            case HciEventCode.HCI_Number_Of_Completed_Packets
                when HciNumberOfCompletedPacketsEvent.TryReadLittleEndian(packet.DataBytes.Span, out var evt):
                LogEventPacketControllerToHost(evt, packet.DataBytes);
                Debug.Assert(_leAclPacketQueue is not null);
#pragma warning disable CS0618 // This is the only place where its fine to enqueue this event
                _leAclPacketQueue?.OnHciNumberOfPacketsEvent(evt);
#pragma warning restore CS0618 // Type or member is obsolete
                PublishMessage(evt);
                break;
            case HciEventCode.HCI_LE_Meta
                when HciLeMetaEvent.TryReadLittleEndian(packet.DataBytes.Span, out var leMetaEvent):
                OnReceivedMetaEvent(leMetaEvent, packet.DataBytes);
                break;
            case HciEventCode.None:
            default:
                LogPacketControllerToHost(
                    packet,
                    packet.DataBytes,
                    $"{packet.EventCode.ToString().ToUpperInvariant()}_EVENT"
                );
                break;
        }
    }

    private void OnReceivedMetaEvent(HciLeMetaEvent metaEvt, ReadOnlyMemory<byte> packetPayloadBytes)
    {
        switch (metaEvt.SubEventCode)
        {
            case HciLeMetaSubEventType.HCI_LE_Connection_Update_Complete
                when HciLeConnectionUpdateCompleteEvent.TryReadLittleEndian(metaEvt.Parameters.Span, out var evt):
                LogEventPacketControllerToHost(evt, packetPayloadBytes);
                if (Device.TryGetConnection(evt.ConnectionHandle, out var updated))
                    updated.OnConnectionUpdateCompleteEvent(evt);
                PublishMessage(evt);
                break;
            case HciLeMetaSubEventType.HCI_LE_Data_Length_Change
                when HciLeDataLengthChangeEvent.TryReadLittleEndian(metaEvt.Parameters.Span, out var evt):
                LogEventPacketControllerToHost(evt, packetPayloadBytes);
                if (Device.TryGetConnection(evt.ConnectionHandle, out var conn))
                    conn.GattServer.OnHciLeDataLengthChangeEvent(evt);
                PublishMessage(evt);
                break;
            case HciLeMetaSubEventType.HCI_LE_Connection_Complete
                when HciLeConnectionCompleteEvent.TryReadLittleEndian(metaEvt.Parameters.Span, out var evt):
                OnConnectionComplete(evt.ToEnhanced(), packetPayloadBytes);
                break;
            case HciLeMetaSubEventType.HCI_LE_Enhanced_Connection_Complete_V1
            or HciLeMetaSubEventType.HCI_LE_Enhanced_Connection_Complete_v2
                when HciLeEnhancedConnectionCompleteV1Event.TryReadLittleEndian(metaEvt.Parameters.Span, out var evt):
                OnConnectionComplete(evt, packetPayloadBytes);
                break;
            case HciLeMetaSubEventType.HCI_LE_PHY_Update_Complete
                when HciLePhyUpdateCompleteEvent.TryReadLittleEndian(metaEvt.Parameters.Span, out var evt):
                LogEventPacketControllerToHost(evt, packetPayloadBytes);
                PublishMessage(evt);
                break;
            case HciLeMetaSubEventType.HCI_LE_Extended_Advertising_Report
                when HciLeExtendedAdvertisingReportEvent.TryReadLittleEndian(metaEvt.Parameters.Span, out var evt):
                PublishMessage(evt);
                break;
            case HciLeMetaSubEventType.HCI_LE_Advertising_Set_Terminated
                when HciLeAdvertisingSetTerminatedEvent.TryReadLittleEndian(metaEvt.Parameters.Span, out var evt):
                LogEventPacketControllerToHost(evt, packetPayloadBytes);
                PublishMessage(evt);
                break;
            default:
                LogPacketControllerToHost(
                    metaEvt,
                    packetPayloadBytes,
                    $"{metaEvt.SubEventCode.ToString().ToUpperInvariant()}_EVENT"
                );
                break;
        }
    }

    private void LogCommandHostToController<T>(HciCommandPacket<T> packet)
        where T : IHciCommand
    {
        using (_logger?.ForContext("PacketPayload", packet.ToArrayLittleEndian()))
        using (_logger?.ForContext("@Packet", packet.Data))
        {
            _logger?.LogPacketTransmission("Host", "Controller", $"{T.OpCode.ToString().ToUpperInvariant()}_COMMAND");
        }
    }

    private void LogEventPacketControllerToHost<T>(T packet, ReadOnlyMemory<byte> packetPayloadBytes)
        where T : IHciEvent<T>
    {
        string packetName = packet is IHciLeMetaEvent<T> p
            ? $"{p.SubEventCode.ToString().ToUpperInvariant()}_EVENT"
            : $"{T.EventCode.ToString().ToUpperInvariant()}_EVENT";
        LogPacketControllerToHost(packet, packetPayloadBytes, packetName);
    }

    private void LogPacketControllerToHost<T>(T packet, ReadOnlyMemory<byte> packetPayloadBytes, string packetName)
    {
        using (
            _logger?.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["@Packet"] = packet,
                    ["PacketPayload"] = packetPayloadBytes.ToArray(),
                }
            )
        )
        {
            _logger?.LogPacketTransmission("Controller", "Host", packetName);
        }
    }

    /// <inheritdoc />
    public IDisposable Subscribe(IMessageSink sink) => _sinks.Subscribe(sink);

    private void PublishMessage<T>(in T message)
        where T : allows ref struct => _sinks.Publish(message);

    /// <summary> Ends the session: no answer comes any more, so what was sent and what waits ends at once </summary>
    public void Dispose()
    {
        OnTransportFailed(_disposed);
        _leAclPacketQueue?.Dispose();
        Commands.Dispose();
    }
}
