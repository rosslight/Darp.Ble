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
/// <param name="hciDevice">The owning HCI device.</param>
/// <param name="transportLayer">The transport used to exchange packets with the controller.</param>
/// <param name="logger">An optional logger.</param>
internal sealed partial class HciHost(HciDevice hciDevice, ITransportLayer transportLayer, ILogger<HciHost>? logger)
    : IMessageSource,
        IDisposable
{
    // The longest time a timer takes
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly MessageSinks _sinks = new();
    private readonly ITransportLayer _transportLayer = transportLayer;
    private readonly ILogger<HciHost>? _logger = logger;

    // Commands go one at a time
    private readonly SemaphoreSlim _packetInFlightSemaphore = new(1);

    // Guards the fields below: the transport's thread reports the controller's room, the sending command takes it
    private readonly Lock _roomLock = new();

    // Whether the controller reported room for a command since the last one was sent (Core Vol 4 Part E 4.4).
    // Every Command Complete and Command Status reports it, also the ones for no command (opcode 0x0000). Commands go
    // one at a time, so one report of room is enough; a command that is never answered keeps the next one waiting
    // for the controller's next report. After a reset there is room for one
    private bool _hasRoom = true;

    // Counts the reports, so a command that was not sent after all gives its room back only if no report came since
    private int _roomReports;

    // Completes once the room of the next report is noted
    private TaskCompletionSource _nextReport = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The commands the controller still has to answer: the one in flight and those that timed out, with the time their
    // answer counts as lost. An answer names only the opcode, so a command waits for the answer to an earlier one with its
    // opcode, but not for good: until 1.5 command timeouts after the earlier one was sent, and at least half a command
    // timeout after its sender gave up. Counting from the sending gives the controller as long to answer a command that
    // was sent late in its timeout.
    // The clock of a command stands still while it is held back, so the wait does not use up its timeout. Once the wait is
    // over it runs on before the command queues again, so a command that starts to queue later, with the same timeout, has
    // a later deadline. That does not hold for one that is itself held back after it waited behind another command. Every
    // command sent takes time from those behind it, as any slow command does. The clock stands still only if the
    // controller has room when the wait starts, as one that fell silent answers nothing, and for the longest the first
    // wait may take, 1.5 command timeouts at most. So commands whose answers are all lost do not add up their waits
    private readonly Dictionary<HciOpCode, long> _unanswered = [];

    // The command whose sender waits for the answer
    private HciOpCode? _inFlight;

    // How many disconnects the controller did not answer yet, also those whose answer counts as lost, and the link they are
    // all for. An answer names no link, so once they are for different ones, none can be told until all are answered. Null
    // then, and also once the link is down
    private int _openDisconnects;
    private AclConnection? _disconnecting;

    // The peer the controller was asked to connect to and did not report the end of the attempt for
    private (byte Type, UInt48 Address)? _connectingTo;

    // The report of a link to that peer on the handle of the known one, which came before the answer to the attempt. Only the
    // answer tells whether it is a repeat
    private (HciLeEnhancedConnectionCompleteV1Event Up, AclConnection Known)? _undecidedLink;

    // Cancelled when the transport failed, and why; set once on the transport's thread, read by every command
    private readonly CancellationTokenSource _transportGone = new();
    private Exception? _transportFailure;

    // Set once by ResetAsync, as it needs the controller's buffer sizes
    private AclPacketQueue? _leAclPacketQueue;

    // Data that came before its link. Only the transport's thread uses it
    private readonly EarlyAclData _earlyAclData = new(hciDevice.TimeProvider, logger);

    // False from the answer to a reset until the controller is set up. No link comes up meanwhile, so data without a link is
    // of one from before the reset. The transport's thread clears it; ResetAsync sets it before any command that leads to a link
    private bool _isSetUp;

    // Packets before the first reset are ignored. Only the transport's thread uses it, and sets it with the answer to the
    // reset, so that nothing the controller sends right behind that answer is lost
    private bool _isResetDoneAtLeastOnce;

    /// <summary>Raised once when the transport encounters a fatal failure or the controller behind it reports a hardware error.</summary>
    public event EventHandler<HciTransportFailedEventArgs>? TransportFailed;

    /// <summary>Gets the owning HCI device.</summary>
    public HciDevice Device { get; } = hciDevice;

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
        await _transportLayer.InitializeAsync(OnReceivedPacket, OnTransportFailed, token).ConfigureAwait(false);
        Activity? activity = Logging.StartInitializeHciHostActivity();
        try
        {
            // Reset the controller
            await this.QueryCommandCompletionAsync<HciResetCommand, HciResetResult>(token).ConfigureAwait(false);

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
            HciReadLocalVersionInformationResult version = await this.QueryCommandCompletionAsync<
                HciReadLocalVersionInformationCommand,
                HciReadLocalVersionInformationResult
            >(token)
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

            await this.QueryCommandCompletionAsync<HciSetEventMaskCommand, HciSetEventMaskResult>(
                    new HciSetEventMaskCommand((EventMask)0x3dbff807bffb9fff),
                    token
                )
                .ConfigureAwait(false);
            // Without LE Remote Connection Parameter Request (bit 5): this host does not answer it, and while it is
            // masked the controller answers the peer's request itself (Core Vol 6 Part B 5.1.7)
            await this.QueryCommandCompletionAsync<HciLeSetEventMaskCommand, HciLeSetEventMaskResult>(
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
            // A repeated reset replaces the queue; the links of the old one are gone
            _leAclPacketQueue?.Dispose();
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
        var le = await this.QueryCommandCompletionAsync<HciLeReadBufferSizeCommandV1, HciLeReadBufferSizeResultV1>(
                token
            )
            .ConfigureAwait(false);
        if (le is { LeAclDataPacketLength: > 0, TotalNumLeAclDataPackets: > 0 })
            return (le.LeAclDataPacketLength, le.TotalNumLeAclDataPackets);
        // Zero: LE links share the BR/EDR buffers (Core Vol 4 Part E 7.8.2)
        var shared = await this.QueryCommandCompletionAsync<HciReadBufferSizeCommand, HciReadBufferSizeResult>(token)
            .ConfigureAwait(false);
        if (shared is { AclDataPacketLength: > 0, TotalNumAclDataPackets: > 0 })
            return (shared.AclDataPacketLength, shared.TotalNumAclDataPackets);
        throw new HciException("The controller has no buffers for ACL data");
    }

    /// <summary> Runs a setup command nothing depends on, so the controller may reject it; its answer is in the log and the traces </summary>
    private async Task RunOptionalCommandAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResponse
    >(TCommand command, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TResponse : unmanaged, ICommandStatusResult, IBinaryReadable<TResponse>
    {
        try
        {
            await this.QueryCommandCompletionAsync<TCommand, TResponse>(command, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HciCommandFailedException)
        {
            // Whatever the reason, the setup goes on without it
        }
    }

    /// <summary> Query a command expecting a <typeparamref name="TEvent"/> </summary>
    /// <param name="command"> The command to be sent </param>
    /// <param name="timeout"> How long the command may wait for its turn and its answer, or null for <see cref="HciSettings.CommandTimeout"/>, which tells when it may take longer </param>
    /// <param name="onSent"> Called once the transport took the command, before the returned task ends. From then on the controller may act on it, whatever the task says. Must not block </param>
    /// <param name="cancellationToken"> The cancellation token to cancel the operation </param>
    /// <typeparam name="TCommand"> The type of the command </typeparam>
    /// <typeparam name="TEvent"> The type of the event packet </typeparam>
    /// <returns> The parameters of the response packet </returns>
    /// <exception cref="HciCommandFailedException"> The controller refused the command, whichever event told it </exception>
    /// <exception cref="TimeoutException"> The controller did not answer in time </exception>
    /// <exception cref="HciException"> The transport failed or refused the command, or the answer could not be read </exception>
    public async Task<TEvent> QueryCommandAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TEvent
    >(TCommand command, TimeSpan? timeout, Action? onSent, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TEvent : IHciEvent<TEvent>
    {
        ObjectDisposedException.ThrowIf(Device.IsDisposed, this);
        timeout ??= Device.Settings.CommandTimeout;
        using var handler = new HciPacketInFlightHandler<TCommand, TEvent>(this);
        (TEvent response, Activity? activity) = await handler
            .QueryAsync(command, timeout.Value, onSent, cancellationToken)
            .ConfigureAwait(false);
        activity?.Dispose();
        return response;
    }

    /// <summary> Query a command expecting a <see cref="HciCommandCompleteEvent{TParameters}"/> </summary>
    /// <param name="command"> The command to be sent </param>
    /// <param name="timeout"> How long the command may wait for its turn and its answer, or null for <see cref="HciSettings.CommandTimeout"/>, which tells when it may take longer </param>
    /// <param name="cancellationToken"> The cancellation token to cancel the operation </param>
    /// <typeparam name="TCommand"> The type of the command </typeparam>
    /// <typeparam name="TResponse"> The type of the parameters of the response packet </typeparam>
    /// <returns> The parameters of the response packet, of a command the controller accepted </returns>
    /// <exception cref="HciCommandFailedException"> The controller refused the command, whichever event told it </exception>
    /// <exception cref="TimeoutException"> The controller did not answer in time </exception>
    /// <exception cref="HciException"> The transport failed or refused the command, or the answer could not be read </exception>
    public async Task<TResponse> QueryCommandCompletionAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TResponse
    >(TCommand command, TimeSpan? timeout, CancellationToken cancellationToken)
        where TCommand : IHciCommand
        where TResponse : ICommandStatusResult, IBinaryReadable<TResponse>
    {
        ObjectDisposedException.ThrowIf(Device.IsDisposed, this);
        timeout ??= Device.Settings.CommandTimeout;
        using var handler = new HciPacketInFlightHandler<TCommand, HciCommandCompleteEvent>(this);
        (HciCommandCompleteEvent response, Activity? activity) = await handler
            .QueryAsync(command, timeout.Value, onSent: null, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (!TResponse.TryReadLittleEndian(response.ReturnParameters.Span, out TResponse? parameters))
            {
                // A refusal may carry the status alone
                if (response.ReturnParameters.Span is [not (byte)HciCommandStatus.Success and var status, ..])
                    throw new HciCommandFailedException(TCommand.OpCode, (HciCommandStatus)status);
                throw new HciException("Command failed because response could not be read");
            }

            activity?.SetDeconstructedTags("Response.Parameters", parameters, orderEntries: true, writeRawBytes: false);
            if (parameters.Status is not HciCommandStatus.Success)
                throw new HciCommandFailedException(TCommand.OpCode, parameters.Status);
            return parameters;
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

    /// <summary> Whether the command could be sent right away </summary>
    internal bool IsCommandSlotFree(HciOpCode opCode)
    {
        lock (_roomLock)
            return _packetInFlightSemaphore.CurrentCount > 0 && _hasRoom && AnswerWait(opCode) == TimeSpan.Zero;
    }

    /// <summary> How long a command has to wait at most for the answer to an earlier one with the same opcode </summary>
    private TimeSpan AnswerWait(HciOpCode opCode)
    {
        if (!_unanswered.TryGetValue(opCode, out long lostAt))
            return TimeSpan.Zero;
        TimeSpan left = Device.TimeProvider.GetElapsedTime(Device.TimeProvider.GetTimestamp(), lostAt);
        return left > TimeSpan.Zero ? ToWholeMilliseconds(left) : TimeSpan.Zero;
    }

    /// <summary> Rounds up, as timers drop fractions of a millisecond </summary>
    private static TimeSpan ToWholeMilliseconds(TimeSpan time) =>
        TimeSpan.FromMilliseconds(Math.Ceiling(time.TotalMilliseconds));

    private long TimestampIn(TimeSpan delay) =>
        Device.TimeProvider.GetTimestamp() + (long)(delay.TotalSeconds * Device.TimeProvider.TimestampFrequency);

    /// <summary>
    /// Waits until no command is in flight, the controller has room for one and answered an earlier one with the same
    /// opcode, and takes the room
    /// </summary>
    /// <remarks> The caller sends its command right away and gives the slot back with <see cref="ReleaseCommandSlot"/> </remarks>
    /// <param name="opCode"> The opcode of the command </param>
    /// <param name="startedAt"> When the timeout of the command started </param>
    /// <param name="timeout"> The timeout of the command </param>
    /// <param name="timeoutSource"> Ends the command after its timeout; set to a later time if the command is held back for its opcode </param>
    /// <param name="cancellationToken"> Ends the wait, also when the timeout is up </param>
    /// <returns> The report the room came from, which <see cref="EnqueuePacket{T}"/> needs to give it back </returns>
    internal async Task<int> WaitForCommandSlotAsync(
        HciOpCode opCode,
        long startedAt,
        TimeSpan timeout,
        CancellationTokenSource timeoutSource,
        CancellationToken cancellationToken
    )
    {
        TimeSpan heldBack = TimeSpan.Zero;
        TimeSpan longestHeldBack = TimeSpan.Zero;
        while (true)
        {
            await _packetInFlightSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            Task nextReport;
            TimeSpan answerWait;
            try
            {
                while (true)
                {
                    // Also when there is room: a command cancelled before it goes is not sent
                    cancellationToken.ThrowIfCancellationRequested();
                    lock (_roomLock)
                    {
                        answerWait = AnswerWait(opCode);
                        if (_hasRoom && answerWait == TimeSpan.Zero)
                        {
                            _hasRoom = false;
                            _inFlight = opCode;
                            return _roomReports;
                        }
                        nextReport = _nextReport.Task;
                        if (_hasRoom)
                            break;
                    }
                    await nextReport.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                _packetInFlightSemaphore.Release();
                throw;
            }
            // Only this command has to wait, so the others go first
            _packetInFlightSemaphore.Release();
            if (longestHeldBack == TimeSpan.Zero)
                longestHeldBack = answerWait;
            long heldBackAt = Device.TimeProvider.GetTimestamp();
            // Not later, whatever happens during the wait
            SetDeadline(timeoutSource, startedAt, timeout, longestHeldBack);
            try
            {
                await nextReport.WaitAsync(answerWait, Device.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The answer is lost
            }
            heldBack += Device.TimeProvider.GetElapsedTime(heldBackAt);
            if (heldBack > longestHeldBack)
                heldBack = longestHeldBack;
            SetDeadline(timeoutSource, startedAt, timeout, heldBack);
        }
    }

    /// <summary> Lets a command end once its timeout and the time it was held back are over </summary>
    private void SetDeadline(CancellationTokenSource timeoutSource, long startedAt, TimeSpan timeout, TimeSpan heldBack)
    {
        // Leaves a negative timeout to the token source, which drops the fraction of a millisecond: -0.5 ms ends at once,
        // -1.5 ms never does, and -2 ms and less it refuses
        if (timeout < TimeSpan.Zero)
            return;
        TimeSpan left = ToWholeMilliseconds(timeout + heldBack - Device.TimeProvider.GetElapsedTime(startedAt));
        timeoutSource.CancelAfter(TimeSpan.FromTicks(Math.Clamp(left.Ticks, 0, MaxTimerDelay.Ticks)));
    }

    /// <summary> Gives the slot taken with <see cref="WaitForCommandSlotAsync"/> back </summary>
    internal void ReleaseCommandSlot()
    {
        lock (_roomLock)
        {
            // The sender may have waited longer than the command timeout
            if (_inFlight is { } opCode && _unanswered.TryGetValue(opCode, out long lostAt))
                _unanswered[opCode] = Math.Max(lostAt, TimestampIn(Device.Settings.CommandTimeout / 2));
            _inFlight = null;
        }
        _packetInFlightSemaphore.Release();
    }

    /// <summary>
    /// Publishes an answer of the controller to the command in flight. The answer to one that timed out has no reader any
    /// more, and taken for the answer to a later one it would be wrong, so it only gives room for the next command. Only a
    /// disconnect refused for a link the controller does not know still counts then
    /// </summary>
    private void OnAnswer<T>(
        in T answer,
        HciOpCode opCode,
        byte numHciCommandPackets,
        ReadOnlyMemory<byte> packetPayloadBytes
    )
        where T : IHciEvent<T>
    {
        bool isInFlight;
        bool isLate = false;
        AclConnection? unknownLink;
        (HciLeEnhancedConnectionCompleteV1Event Up, AclConnection Known)? undecided = null;
        lock (_roomLock)
        {
            isInFlight = _inFlight == opCode;
            // Also when nobody waits for the answer any more: the controller still has no such link
            AclConnection? disconnecting = opCode is HciOpCode.HCI_Disconnect ? TakeOpenDisconnect() : null;
            unknownLink = IsUnknownConnection(answer) ? disconnecting : null;
            // Before the room and any log: a disconnect that goes then may hit whoever gets the handle next
            unknownLink?.GoDown();
            // The controller forgot the commands before the reset. None was sent after it yet, as it is still in flight
            if (isInFlight && IsSuccessfulReset(answer))
            {
                _isResetDoneAtLeastOnce = true;
                _isSetUp = false;
                _unanswered.Clear();
                _openDisconnects = 0;
                _disconnecting = null;
                _connectingTo = null;
                _undecidedLink = null;
            }
            // Also with a late answer: the links are gone all the same
            if (IsSuccessfulReset(answer))
                _earlyAclData.DropAll();
            if (opCode is HciOpCode.HCI_LE_Extended_Create_Connection_V1)
                undecided = TakeUndecidedLink(isRefused: IsRefusal(answer));
            // An answer counts as a report at once, so there is no room from before it any more, also not to give back. The
            // room it gives itself is only there once its command got it, or the next one could take the answer
            _roomReports++;
            _hasRoom = false;
            // At once: a command with this opcode sent from here on waits for its own answer
            if (!isInFlight)
                isLate = TakeAnswer(opCode, numHciCommandPackets);
        }
        try
        {
            // Before any log, as the app's logger takes time that would not count
            if (unknownLink is not null && IsKnown(unknownLink))
                _earlyAclData.OnLinkEnded(unknownLink.ConnectionHandle);
            // Only now, as logging takes time in which another command may go
            LogEventPacketControllerToHost(answer, packetPayloadBytes);
        }
        finally
        {
            try
            {
                // Also when the app's logger throws: the controller answered and reported its room all the same
                if (isInFlight)
                    AnswerCommandInFlight(answer, opCode, numHciCommandPackets);
            }
            finally
            {
                // Also when whoever gets the answer throws: a link that counts as down has to end
                if (!TryEndLinks(answer, undecided, unknownLink) && isLate)
                    _logger?.LogLateCommandAnswer(opCode);
            }
        }
    }

    /// <summary> Ends the links an answer showed to be down </summary>
    /// <returns> Whether the host still had the link of a refused disconnect </returns>
    private bool TryEndLinks<T>(
        in T answer,
        (HciLeEnhancedConnectionCompleteV1Event Up, AclConnection Known)? undecided,
        AclConnection? unknownLink
    )
        where T : IHciEvent<T>
    {
        if (undecided is { } decided)
            OnDecided(decided.Up, decided.Known, isRefused: IsRefusal(answer));
        return unknownLink is not null && TryEndUnknownLink(unknownLink);
    }

    private void AnswerCommandInFlight<T>(in T answer, HciOpCode opCode, byte numHciCommandPackets)
        where T : IHciEvent<T>
    {
        PublishMessage(answer);
        // Only now, so the next command cannot take the answer
        lock (_roomLock)
            TakeAnswer(opCode, numHciCommandPackets);
    }

    /// <summary> Notes that a disconnect is answered or was not sent after all; the caller holds the lock </summary>
    /// <returns> The link it was for, or null when it cannot be told </returns>
    private AclConnection? TakeOpenDisconnect()
    {
        // An answer to no disconnect
        if (_openDisconnects == 0)
            return null;
        AclConnection? link = _disconnecting;
        _openDisconnects--;
        if (_openDisconnects == 0)
            _disconnecting = null;
        return link;
    }

    /// <summary> Whether the controller refused a command because it has no link with the handle, whichever event told it </summary>
    private static bool IsUnknownConnection<T>(in T answer)
        where T : IHciEvent<T> =>
        answer
            is HciCommandStatusEvent { Status: HciCommandStatus.UnknownConnectionIdentifier }
                or HciCommandCompleteEvent
                {
                    ReturnParameters.Span: [(byte)HciCommandStatus.UnknownConnectionIdentifier, ..]
                };

    /// <summary> Whether the controller refused a command, whichever event told it </summary>
    private static bool IsRefusal<T>(in T answer)
        where T : IHciEvent<T> =>
        answer
            is HciCommandStatusEvent { Status: not HciCommandStatus.Success }
                or HciCommandCompleteEvent { ReturnParameters.Span: [not (byte)HciCommandStatus.Success, ..] };

    /// <summary>
    /// The controller refused to take a link down because it has none with the handle, so the link is down. A Disconnection
    /// Complete that still comes finds no link any more. On the read loop, so no later link can take the handle meanwhile
    /// </summary>
    /// <returns> Whether the host still had the link </returns>
    private bool TryEndUnknownLink(AclConnection link)
    {
        if (!IsKnown(link))
            return false;
        try
        {
            _logger?.LogUnknownLink(link.ConnectionHandle);
        }
        finally
        {
            // Also when the app's logger throws: nothing is sent on the link any more, so what waits has to fail
            EndLostLink(link);
        }
        return true;
    }

    /// <summary> Whether the host still has the link. Its Disconnection Complete may have come before the refusal, and the handle may belong to a later link by now </summary>
    private bool IsKnown(AclConnection link) =>
        Device.TryGetConnection(link.ConnectionHandle, out AclConnection? current) && current == link;

    /// <summary> The controller has no such link any more but did not report its end, so the host does in its place </summary>
    private void EndLostLink(AclConnection link) =>
        OnDisconnectionComplete(
            new HciDisconnectionCompleteEvent
            {
                Status = HciCommandStatus.Success,
                ConnectionHandle = link.ConnectionHandle,
                Reason = HciCommandStatus.UnknownConnectionIdentifier,
            }
        );

    /// <summary>
    /// A link came up, or an attempt to connect failed. A handle the host still has a link for means that the controller
    /// repeats itself, which changes nothing, or that the end of that link got lost, which is made up for first
    /// </summary>
    private void OnConnectionComplete(
        HciLeEnhancedConnectionCompleteV1Event evt,
        ReadOnlyMemory<byte> packetPayloadBytes
    )
    {
        if (FindKnownLink(evt) is { } known && !IsRepeat(evt, known, out _))
            MarkDown(known);
        try
        {
            LogEventPacketControllerToHost(evt, packetPayloadBytes);
        }
        finally
        {
            // Also when the app's logger throws: what waits on the known link has to fail
            OnConnectionComplete(evt);
        }
    }

    /// <summary> An attempt to connect was answered; the caller holds the lock </summary>
    /// <returns> The report of a link from before the answer, see <see cref="OnDecided"/> </returns>
    private (HciLeEnhancedConnectionCompleteV1Event Up, AclConnection Known)? TakeUndecidedLink(bool isRefused)
    {
        (HciLeEnhancedConnectionCompleteV1Event Up, AclConnection Known)? undecided = _undecidedLink;
        _undecidedLink = null;
        if (isRefused)
            _connectingTo = null;
        // The link is a new one, so the known one is down. Before the room and any log, as for a disconnect refused
        else if (_connectingTo is not null && undecided is { } link)
            link.Known.GoDown();
        return undecided;
    }

    /// <summary> The answer to an attempt told what a report of a link from before it was </summary>
    private void OnDecided(HciLeEnhancedConnectionCompleteV1Event up, AclConnection known, bool isRefused)
    {
        if (FindKnownLink(up) == known)
            OnConnectionComplete(up);
        // The new link is down again already, and the handle may belong to another one
        else if (!isRefused)
            OnConnectionComplete(
                up with
                {
                    Status = HciCommandStatus.ConnectionFailedToBeEstablishedOrSynchronizationTimeout,
                }
            );
    }

    private AclConnection? FindKnownLink(HciLeEnhancedConnectionCompleteV1Event evt) =>
        evt.Status is HciCommandStatus.Success
        && Device.TryGetConnection(evt.ConnectionHandle, out AclConnection? known)
            ? known
            : null;

    private void OnConnectionComplete(HciLeEnhancedConnectionCompleteV1Event evt)
    {
        bool isUp = evt.Status is HciCommandStatus.Success;
        if (FindKnownLink(evt) is { } known)
        {
            bool isRepeat = IsRepeat(evt, known, out bool isUndecided);
            if (isUndecided)
            {
                lock (_roomLock)
                    _undecidedLink = (evt, known);
                return;
            }
            if (isRepeat)
            {
                _logger?.LogLinkReportedAgain(evt.ConnectionHandle);
                known.OnReportedAgain();
                return;
            }
            MarkDown(known);
            try
            {
                _logger?.LogLinkEndMissed(evt.ConnectionHandle);
            }
            finally
            {
                EndLostLink(known);
            }
        }
        // Of a failed event only the status is valid; it ends the attempt too
        if (!isUp || evt.Role is HciLeConnectionRole.Central)
        {
            lock (_roomLock)
            {
                // Until the controller answers, this may still be the end of an earlier attempt, unless the peer came up
                bool isPeerUp = isUp && _connectingTo == (evt.PeerAddressType, evt.PeerAddress);
                if (isPeerUp || !_unanswered.ContainsKey(HciOpCode.HCI_LE_Extended_Create_Connection_V1))
                    _connectingTo = null;
                // The attempt it may have come from is over
                if (!isUp)
                    _undecidedLink = null;
            }
        }
        Device.OnHciLeEnhancedConnectionCompleteV1EventPacket(evt);
        PublishMessage(evt);
        // Only now, as the owners of the connection have to know it first
        if (isUp && Device.TryGetConnection(evt.ConnectionHandle, out AclConnection? connection))
        {
            foreach (HciAclPacket packet in _earlyAclData.Take(evt.ConnectionHandle))
                connection.Assembler.OnAclPacket(packet);
        }
    }

    /// <summary>
    /// Whether the controller reports a link again that the host has already: the same peer in the same role. Unless the
    /// controller accepted to connect to that peer since, which it only does without a link to it. A central that comes
    /// back on the handle of its lost link looks like a repeat
    /// </summary>
    private bool IsRepeat(HciLeEnhancedConnectionCompleteV1Event evt, AclConnection known, out bool isUndecided)
    {
        isUndecided = false;
        if (
            evt.PeerAddress != known.PeerAddress
            || evt.PeerAddressType != known.PeerAddressType
            || evt.Role != known.Role
        )
        {
            return false;
        }
        lock (_roomLock)
        {
            // Its owner would not learn of a peer that came back
            if (known.IsDown || known.IsGivenUp)
                return false;
            if (evt.Role is not HciLeConnectionRole.Central || _connectingTo != (evt.PeerAddressType, evt.PeerAddress))
                return true;
            isUndecided = _unanswered.ContainsKey(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
            return isUndecided;
        }
    }

    /// <summary>
    /// Nothing is sent on the link and no disconnect for it from now on. Comes before any log: the app's logger takes time,
    /// in which either may be about to go to whoever gets the handle next
    /// </summary>
    private void MarkDown(AclConnection link)
    {
        lock (_roomLock)
            link.GoDown();
    }

    private void OnDisconnectionComplete(HciDisconnectionCompleteEvent evt, ReadOnlyMemory<byte> packetPayloadBytes)
    {
        bool isDown = evt.Status is HciCommandStatus.Success;
        // First of all, as nothing may be sent on the link from here on
        if (isDown && Device.TryGetConnection(evt.ConnectionHandle, out AclConnection? ended))
            MarkDown(ended);
        try
        {
            // Before any log, as the app's logger takes time that would not count
            if (isDown)
                _earlyAclData.OnLinkEnded(evt.ConnectionHandle);
            LogEventPacketControllerToHost(evt, packetPayloadBytes);
        }
        finally
        {
            // Also when the app's clock or logger throws: nothing is sent on the link any more, so what waits has to fail
            OnDisconnectionComplete(evt);
        }
    }

    private void OnDisconnectionComplete(HciDisconnectionCompleteEvent evt)
    {
        try
        {
            // The owners of the connection learn why it ended before anything waiting on it fails
            PublishMessage(evt);
        }
        finally
        {
            // Also when an owner throws: the other links need the buffers of this one. With another status the controller
            // could not take the link down, so it is still up
            if (
                evt.Status is HciCommandStatus.Success
                && Device.TryGetConnection(evt.ConnectionHandle, out AclConnection? connection)
            )
            {
                RemoveEndedLink(connection, evt);
            }
        }
    }

    private void RemoveEndedLink(AclConnection connection, HciDisconnectionCompleteEvent evt)
    {
        try
        {
            connection.OnDisconnectEvent(evt);
        }
        finally
        {
            Device.RemoveConnection(evt.ConnectionHandle, evt.Reason);
            // Only now, so a disconnect sent meanwhile cannot find the link again
            lock (_roomLock)
            {
                if (_disconnecting == connection)
                    _disconnecting = null;
            }
        }
    }

    private static bool IsSuccessfulReset<T>(in T answer)
        where T : IHciEvent<T> =>
        answer
            is HciCommandCompleteEvent
            {
                CommandOpCode: HciOpCode.HCI_Reset,
                ReturnParameters.Span: [(byte)HciCommandStatus.Success, ..]
            };

    /// <summary>
    /// Notes that a command is answered and the room the answer gives, and wakes the commands waiting for it; the caller
    /// holds the lock and counted the report
    /// </summary>
    /// <returns> Whether a command with the opcode was unanswered </returns>
    private bool TakeAnswer(HciOpCode opCode, byte numHciCommandPackets)
    {
        _hasRoom = numHciCommandPackets > 0;
        _nextReport.TrySetResult();
        _nextReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _unanswered.Remove(opCode);
    }

    /// <summary> The link a disconnect is for, or null when it has none or the command is another one </summary>
    internal AclConnection? GetLinkToDisconnect<T>(in T command)
        where T : IHciCommand =>
        command is HciDisconnectCommand disconnect
        && Device.TryGetConnection(disconnect.ConnectionHandle, out AclConnection? link)
            ? link
            : null;

    /// <summary> Sends a command; the caller holds the slot and the room <see cref="WaitForCommandSlotAsync"/> took </summary>
    /// <param name="packet"> The packet to be enqueued </param>
    /// <param name="link"> The link to disconnect, from <see cref="GetLinkToDisconnect"/> </param>
    /// <param name="roomReport"> The report the room came from </param>
    /// <param name="cancellationToken"> Withdraws the command until it is sent </param>
    /// <exception cref="HciException"> The transport did not take the command, or the link to disconnect is down </exception>
    /// <remarks> What the app's logger throws goes to the caller as it is; the command is not sent then </remarks>
    internal void EnqueuePacket<T>(
        HciCommandPacket<T> packet,
        AclConnection? link,
        int roomReport,
        CancellationToken cancellationToken
    )
        where T : IHciCommand
    {
        try
        {
            LogCommandHostToController(packet);
        }
        catch
        {
            lock (_roomLock)
                GiveRoomBack(roomReport);
            throw;
        }
        AclConnection? disconnectingBefore;
        // Before the transport gets it: the answer may come before the call returns
        lock (_roomLock)
        {
            ThrowIfWithdrawn(packet, link, roomReport, cancellationToken);
            disconnectingBefore = _disconnecting;
            if (T.OpCode is HciOpCode.HCI_Disconnect)
            {
                _disconnecting = _openDisconnects == 0 || _disconnecting == link ? link : null;
                _openDisconnects++;
            }
            if (packet.Data is HciLeExtendedCreateConnectionV1Command connect)
            {
                _connectingTo = (connect.PeerAddressType, connect.PeerAddress);
                _undecidedLink = null;
            }
            _unanswered[T.OpCode] = TimestampIn(Device.Settings.CommandTimeout * 1.5);
        }
        try
        {
            _transportLayer.Enqueue(packet);
        }
        catch (Exception e)
        {
            lock (_roomLock)
            {
                _unanswered.Remove(T.OpCode);
                if (T.OpCode is HciOpCode.HCI_LE_Extended_Create_Connection_V1)
                    _connectingTo = null;
                if (T.OpCode is HciOpCode.HCI_Disconnect)
                {
                    TakeOpenDisconnect();
                    // The disconnects still open are the ones from before, unless their link went down since
                    if (
                        _openDisconnects > 0
                        && disconnectingBefore is not null
                        && Device.TryGetConnection(disconnectingBefore.ConnectionHandle, out AclConnection? current)
                        && current == disconnectingBefore
                    )
                    {
                        _disconnecting = disconnectingBefore;
                    }
                }
                GiveRoomBack(roomReport);
            }
            throw new HciException($"The HCI transport did not take {T.OpCode}", e);
        }
    }

    /// <summary>
    /// Gives up a command right before it is sent: logging it takes time, in which its caller may have cancelled it, or the
    /// link of a disconnect may have gone down and its handle to another one; the caller holds the lock
    /// </summary>
    private void ThrowIfWithdrawn<T>(
        HciCommandPacket<T> packet,
        AclConnection? link,
        int roomReport,
        CancellationToken cancellationToken
    )
        where T : IHciCommand
    {
        bool isLinkGone =
            link is { IsDown: true } || (GetLinkToDisconnect(packet.Data) is { } current && current != link);
        if (!cancellationToken.IsCancellationRequested && !isLinkGone)
            return;
        GiveRoomBack(roomReport);
        cancellationToken.ThrowIfCancellationRequested();
        // As the controller would answer
        throw new HciCommandFailedException(T.OpCode, HciCommandStatus.UnknownConnectionIdentifier);
    }

    /// <summary>
    /// Notes that the command in flight was not sent after all, so the room is still there, unless the controller reported
    /// since; the caller holds the lock
    /// </summary>
    private void GiveRoomBack(int roomReport)
    {
        // No answer comes, so an entry in _unanswered is of an earlier command and does not get more time
        _inFlight = null;
        if (_roomReports == roomReport)
            _hasRoom = true;
    }

    private void OnReceivedPacket(HciPacket packet)
    {
        _earlyAclData.DropExpired();
        switch (packet)
        {
            case { PacketType: HciPacketType.HciEvent }
                when HciPacketEvent.TryReadLittleEndian(packet.Pdu, out HciPacketEvent x):
                OnReceivedHciEventPacket(x);
                break;
            case { PacketType: HciPacketType.HciAclData }
                when HciAclPacket.TryReadLittleEndian(packet.Pdu, out HciAclPacket x):
                if (!_isResetDoneAtLeastOnce)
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
                    if (_isSetUp)
                        _earlyAclData.Add(x);
                    else
                        _earlyAclData.Drop(x);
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
        _earlyAclData.LogDropped();
    }

    /// <summary> Cancelled when the transport failed; nothing the controller would answer arrives any more </summary>
    internal CancellationToken TransportGone => _transportGone.Token;

    /// <summary> Why the transport failed, once it did </summary>
    internal Exception? TransportFailure => Volatile.Read(ref _transportFailure);

    /// <summary>
    /// The transport reported that it failed, or it refused an ACL packet, after which no link works any more. Or the
    /// controller reported a hardware error: it lost its links and does nothing until a reset, so nothing gets through either
    /// </summary>
    private void OnTransportFailed(Exception exception)
    {
        // Only the first failure counts: the transport may report the one that refused a packet too
        if (Interlocked.CompareExchange(ref _transportFailure, exception, comparand: null) is not null)
            return;
        try
        {
            // The owners of the links learn about it before anything waiting on the transport fails. A transport that
            // takes no more packets because the device was disposed did not fail
            if (!Device.IsDisposed)
                TransportFailed?.Invoke(this, new HciTransportFailedEventArgs(exception));
        }
        finally
        {
            _leAclPacketQueue?.Close(exception);
            // The commands that wait fail on other threads: what follows, up to the app's code, may close the adapter and
            // must not block the read loop, which closing waits for
            _ = _transportGone.CancelAsync();
        }
    }

    /// <summary> The device is disposed; its links are no longer reported as stalled </summary>
    internal void StopWatchingLinks() => _leAclPacketQueue?.Dispose();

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
        if (!_isResetDoneAtLeastOnce && !IsAnswerToReset(packet))
        {
            using (_logger?.ForContext("PacketPayload", packet.DataBytes.ToArray()))
            {
                _logger?.LogPacketTransmissionWarning(
                    "Controller",
                    "Host",
                    $"{packet.EventCode.ToString().ToUpperInvariant()}_EVENT",
                    "ignored because the host was not reset yet!"
                );
            }
            return;
        }
        switch (packet.EventCode)
        {
            case HciEventCode.HCI_Command_Complete
                when HciCommandCompleteEvent.TryReadLittleEndian(packet.DataBytes.Span, out var evt):
                OnAnswer(evt, evt.CommandOpCode, evt.NumHciCommandPackets, packet.DataBytes);
                break;
            case HciEventCode.HCI_Disconnection_Complete
                when HciDisconnectionCompleteEvent.TryReadLittleEndian(packet.DataBytes.Span, out var evt):
                OnDisconnectionComplete(evt, packet.DataBytes);
                break;
            case HciEventCode.HCI_Command_Status
                when HciCommandStatusEvent.TryReadLittleEndian(packet.DataBytes.Span, out var evt):
                OnAnswer(evt, evt.CommandOpCode, evt.NumHciCommandPackets, packet.DataBytes);
                break;
            case HciEventCode.HCI_Hardware_Error
                when HciHardwareErrorEvent.TryReadLittleEndian(packet.DataBytes.Span, out var evt):
                LogEventPacketControllerToHost(evt, packet.DataBytes);
                _logger?.LogHardwareError(evt.HardwareCode);
                PublishMessage(evt);
                OnTransportFailed(new HciHardwareErrorException(evt.HardwareCode));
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
    /// <inheritdoc />
    public IDisposable Subscribe(IMessageSink sink) => _sinks.Subscribe(sink);

    private void PublishMessage<T>(in T message)
        where T : allows ref struct => _sinks.Publish(message);

    public void Dispose()
    {
        _leAclPacketQueue?.Dispose();
        _transportGone.Dispose();
        _packetInFlightSemaphore.Dispose();
    }
}
