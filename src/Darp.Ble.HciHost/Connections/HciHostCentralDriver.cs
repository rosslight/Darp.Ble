using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Gap;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost.Connections;

/// <summary>
/// Connects to peripherals with the controller's extended create connection. Owns every link that comes up as a central
/// until an attempt to connect hands it out; the ones no attempt waits for are taken down
/// </summary>
internal sealed partial class HciHostCentralDriver : ICentralDriver, IAsyncDisposable
{
    private static readonly TimeSpan MinSupervisionTimeout = TimeSpan.FromMilliseconds(720);

    private readonly HciDevice _device;
    private readonly HciHostObserverDriver _observer;
    private readonly ILogger _logger;
    private readonly IDisposable _subscription;

    // The controller initiates one connection at a time; further attempts wait for their turn.
    // Without its wait handle the semaphore holds nothing to dispose
#pragma warning disable CA2213
    private readonly SemaphoreSlim _attempts = new(1, 1);
#pragma warning restore CA2213

    // Guards the fields below and the end of the attempt: the read loop reports the end while the caller may give up
    private readonly Lock _lock = new();

    // The attempt a caller waits for
    private ConnectAttempt? _attempt;

    // Whether the end of an earlier attempt, which could not be taken back, was not reported yet
    private bool _hasLeftover;

    // The links being taken down that nobody waits for, except closing the adapter
    private readonly List<Task> _takeDowns = [];

    // The links the core never got and the controller did not take down; closing the adapter tries again
    private readonly List<HciHostConnectionDriver> _stayingUp = [];

    public HciHostCentralDriver(HciDevice device, HciHostObserverDriver observer, ILogger logger)
    {
        _device = device;
        _observer = observer;
        _logger = logger;
        _subscription = device.Host.Subscribe(this);
        device.Host.TransportFailed += OnTransportFailed;
    }

    public async Task<IConnectionDriver> ConnectAsync(
        BleAddress address,
        BleConnectionParameters parameters,
        IConnectionSink sink,
        CancellationToken cancellationToken
    )
    {
        // The controller needs the address type; an address without it, e.g. parsed from text, takes the type it was heard with
        if (address.Type is BleAddressType.NotAvailable)
        {
            address = _observer.TypeOf(address.Value) is { } type
                ? address with
                {
                    Type = type,
                }
                : throw new BleConnectException(
                    BleConnectErrorKind.Unreachable,
                    $"The address type of {address} is unknown; scan until the device is heard, then connect"
                );
        }
        ushort interval = HciTiming.ToConnectionIntervalUnits(
            parameters.ConnectionInterval,
            nameof(parameters.ConnectionInterval)
        );
        // Six missed connection events, but not shorter than v1's 720 ms
        TimeSpan supervision = parameters.ConnectionInterval * 6;
        ushort supervisionTimeout = HciTiming.ToSupervisionTimeoutUnits(
            supervision > MinSupervisionTimeout ? supervision : MinSupervisionTimeout,
            "supervision timeout"
        );
        await _attempts.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CancelLeftoverAsync(cancellationToken).ConfigureAwait(false);
            var attempt = new ConnectAttempt(sink, address);
            // Before the command, so a fast connection complete event cannot be missed
            lock (_lock)
                _attempt = attempt;
            try
            {
                return await ConnectAsync(attempt, address, interval, supervisionTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                End(attempt);
            }
        }
        finally
        {
            _attempts.Release();
        }
    }

    /// <summary> Runs the attempt; when it fails, nothing is left of it at the controller if that was possible </summary>
    private async Task<HciHostConnectionDriver> ConnectAsync(
        ConnectAttempt attempt,
        BleAddress address,
        ushort interval,
        ushort supervisionTimeout,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await StartAsync(attempt, address, interval, supervisionTimeout, cancellationToken).ConfigureAwait(false);
            return await attempt
                .TakeLinkAsync(Timeout.InfiniteTimeSpan, _device.TimeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or BleConnectException)
        {
            BleException? failure = await TakeBackAsync(attempt).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                // Without a status the controller never told what became of the command
                if (!attempt.IsStarted && e is BleConnectException { NativeCode: null } unanswered)
                    failure = unanswered;
                throw failure is null
                    ? new OperationCanceledException("Connecting was cancelled", cancellationToken)
                    : new OperationCanceledException(
                        "Connecting was cancelled, but the controller may go on with it",
                        failure,
                        cancellationToken
                    );
            }
            // The caller needs to know why connecting failed
            if (failure is not null)
                _logger.LogAttemptNotTakenBack(failure);
            throw;
        }
    }

    /// <summary> Nobody waits for the attempt any more; what the controller still reports of it has no owner </summary>
    private void End(ConnectAttempt attempt)
    {
        TaskCompletionSource? start = null;
        lock (_lock)
        {
            _attempt = null;
            if (attempt.MayRun)
                _hasLeftover = true;
            if (attempt.UntakenLink is { } link)
                start = AddTakeDown(link);
        }
        start?.SetResult();
    }

    [MessageSink]
    private void OnConnectionComplete(HciLeEnhancedConnectionCompleteV1Event hciEvent)
    {
        bool isUp = hciEvent.Status is HciCommandStatus.Success;
        // A link a central made to our peripheral role. Of a failed event only the status is valid
        if (isUp && hciEvent.Role is not HciLeConnectionRole.Central)
            return;
        TaskCompletionSource start;
        lock (_lock)
        {
            // The end of an earlier attempt comes before the controller accepts the next one
            ConnectAttempt? attempt = _hasLeftover ? null : _attempt;
            _hasLeftover = false;
            if (!isUp)
            {
                attempt?.Fail(
                    new BleConnectException(
                        BleConnectErrorKind.Unreachable,
                        $"The controller could not connect: {hciEvent.Status}",
                        (int)hciEvent.Status
                    )
                );
                return;
            }
            if (!_device.TryGetConnection(hciEvent.ConnectionHandle, out AclConnection? connection))
                return;
            if (attempt is not null && attempt.WaitsFor(hciEvent))
            {
#pragma warning disable CA2000 // Whoever takes the link from the attempt owns it
                attempt.Succeed(new HciHostConnectionDriver(connection, attempt.Sink, _logger));
#pragma warning restore CA2000
                return;
            }
#pragma warning disable CA2000 // Taking the link down disposes it
            start = AddTakeDown(new HciHostConnectionDriver(connection, sink: null, _logger));
#pragma warning restore CA2000
            // The controller's one attempt ended with this link, so the link waited for does not come up any more. Last, as
            // the app may close the adapter once it knows
            attempt?.Fail(
                new BleConnectException(
                    BleConnectErrorKind.Unreachable,
                    "The controller connected to another device than the one asked for"
                )
            );
        }
        start.SetResult();
    }

    /// <summary>
    /// Makes closing the adapter wait until a link that nobody waits for is down. Otherwise it would stay up, and its
    /// peripheral could not be connected again. The caller holds the lock
    /// </summary>
    /// <returns> Starts taking the link down; to be set once the lock is released, as this logs and sends a command </returns>
    private TaskCompletionSource AddTakeDown(HciHostConnectionDriver link)
    {
        var start = new TaskCompletionSource();
        _takeDowns.RemoveAll(task => task.IsCompleted);
        _takeDowns.Add(TakeDownAsync(link, start.Task));
        return start;
    }

    /// <summary> Tries once more to take down the links that nobody waits for and that stayed up; <see cref="DisposeAsync"/> waits for it </summary>
    public void RetryTakeDowns()
    {
        lock (_lock)
        {
            // Not here: taking a link down logs and sends a command
            foreach (HciHostConnectionDriver link in _stayingUp)
                _takeDowns.Add(Task.Run(() => TakeDownAsync(link)));
            _stayingUp.Clear();
        }
    }

    private async Task TakeDownAsync(HciHostConnectionDriver link, Task start)
    {
        await start.ConfigureAwait(false);
        _logger.LogUnownedLink(link.ConnectionHandle);
        await TakeDownAsync(link).ConfigureAwait(false);
    }

    private async Task TakeDownAsync(HciHostConnectionDriver link)
    {
        try
        {
            await link.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            AddStayingUp(link);
            // Nobody else learns of it, and closing the adapter goes on
            _logger.LogUnownedLinkStaysUp(link.ConnectionHandle, e);
            return;
        }
        link.Release();
    }

    /// <summary> Keeps the link until closing the adapter tries again to take it down, or gives it up </summary>
    private void AddStayingUp(HciHostConnectionDriver link)
    {
        HciHostConnectionDriver[] wentDown;
        lock (_lock)
        {
            wentDown = [.. _stayingUp.Where(stayingUp => stayingUp.IsDown)];
            _stayingUp.RemoveAll(wentDown.Contains);
            _stayingUp.Add(link);
        }
        foreach (HciHostConnectionDriver down in wentDown)
            down.Release();
    }

    private void OnTransportFailed(object? sender, HciTransportFailedEventArgs args)
    {
        lock (_lock)
        {
            _attempt?.Fail(
                new BleConnectException(
                    BleConnectErrorKind.Unreachable,
                    "The HCI transport failed while connecting",
                    innerException: args.Exception
                )
            );
        }
    }

    /// <summary> Asks the controller to connect </summary>
    /// <exception cref="BleConnectException"> The controller refused, did not answer or could not be asked </exception>
    private async Task StartAsync(
        ConnectAttempt attempt,
        BleAddress address,
        ushort interval,
        ushort supervisionTimeout,
        CancellationToken cancellationToken
    )
    {
        var command = new HciLeExtendedCreateConnectionV1Command
        {
            InitiatorFilterPolicy = 0x00,
            OwnAddressType = 0x01,
            PeerAddressType = (byte)address.Type,
            PeerAddress = address.Value.ToUInt64(),
            InitiatingPhys = 0b1,
            ScanInterval = 96,
            ScanWindow = 96,
            ConnectionIntervalMin = interval,
            ConnectionIntervalMax = interval,
            MaxLatency = 0,
            SupervisionTimeout = supervisionTimeout,
            MinCeLength = 0,
            MaxCeLength = 0,
        };
        CommandOutcome outcome = await _device
            .Host.SendCommandAsync(
                command,
                link: null,
                read: null,
                onAnswered: answer => OnConnectAnswered(attempt, answer),
                cancellationToken
            )
            .ConfigureAwait(false);
        ThrowIfFailed(outcome, "connect", cancellationToken);
    }

    /// <summary> On the read loop, so what the controller reports next is of this attempt </summary>
    private void OnConnectAnswered(ConnectAttempt attempt, CommandOutcome answer)
    {
        if (!answer.IsAccepted)
            return;
        lock (_lock)
        {
            attempt.IsStarted = true;
            // The controller runs one attempt at a time, so the one before is over
            _hasLeftover = false;
        }
    }

    /// <summary> A command for connecting becomes the failure of the attempt </summary>
    private static void ThrowIfFailed(CommandOutcome outcome, string action, CancellationToken cancellationToken)
    {
        if (outcome.Result is CommandResult.Accepted or CommandResult.Cancelled)
        {
            outcome.ThrowIfFailed(action, cancellationToken);
            return;
        }
        BleConnectErrorKind kind = outcome switch
        {
            {
                Result: CommandResult.Refused,
                Status: HciCommandStatus.CommandDisallowed or HciCommandStatus.ConnectionAlreadyExists
            } => BleConnectErrorKind.Busy,
            { Result: CommandResult.Refused } => BleConnectErrorKind.Rejected,
            { Cause: TimeoutException } => BleConnectErrorKind.TimedOut,
            _ => BleConnectErrorKind.Unreachable,
        };
        Exception failure = outcome.ToException(cancellationToken);
        throw new BleConnectException(
            kind,
            $"The controller could not {action}: {failure.Message}",
            outcome.Result is CommandResult.Refused ? (int)outcome.Status : null,
            failure
        );
    }

    /// <summary> Cancels an earlier attempt that could not be taken back; the controller refuses to connect while it goes on </summary>
    /// <exception cref="BleConnectException"> The controller did not answer or could not be asked </exception>
    private async Task CancelLeftoverAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_hasLeftover)
                return;
        }
        CommandOutcome outcome = await CancelAtControllerAsync(cancellationToken).ConfigureAwait(false);
        // Refused mostly because it does not connect any more; if it does, it refuses the next attempt too
        if (outcome.Result is not CommandResult.Refused)
            ThrowIfFailed(outcome, "cancel connecting", cancellationToken);
    }

    private async Task<CommandOutcome> CancelAtControllerAsync(CancellationToken cancellationToken)
    {
        (CommandOutcome outcome, _) = await _device
            .Host.RunCommandAsync<HciLeCreateConnectionCancelCommand, HciLeCreateConnectionCancelResult>(
                default,
                onAnswered: null,
                cancellationToken
            )
            .ConfigureAwait(false);
        return outcome;
    }

    /// <summary> Takes back an attempt that is given up: cancels it at the controller; a link that came up meanwhile is taken down again </summary>
    /// <returns> Why the controller may still connect or keep the link; null when nothing is left of the attempt </returns>
    private async Task<BleException?> TakeBackAsync(ConnectAttempt attempt)
    {
        if (!attempt.IsStarted)
            return null;
        BleException? refusal = null;
        bool isLost = false;
        if (attempt.MayRun)
        {
            CommandOutcome cancel = await CancelAtControllerAsync(CancellationToken.None).ConfigureAwait(false);
            // With Command Disallowed the attempt ended meanwhile, and its event is on the way. After any other failure
            // the controller may go on connecting, so the end of the attempt decides
            if (!cancel.IsAccepted && !cancel.IsRefusedWith(HciCommandStatus.CommandDisallowed))
            {
                refusal = cancel.ToBleException("cancel connecting");
                isLost = cancel.Result is CommandResult.Unanswered or CommandResult.SessionOver;
            }
        }
        HciHostConnectionDriver raced;
        try
        {
            raced = await attempt
                .TakeLinkAsync(_device.Settings.CommandTimeout, _device.TimeProvider, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (BleConnectException e)
        {
            // Without a status it is the lost controller that ended the attempt, which says nothing about the peer
            return isLost && e.NativeCode is null ? refusal : null;
        }
        catch (TimeoutException e)
        {
            return refusal
                ?? new BleException(
                    "The controller did not report the end of the cancelled attempt",
                    isTransient: true,
                    nativeCode: null,
                    e
                );
        }
        try
        {
            await raced.DisconnectAsync().ConfigureAwait(false);
        }
        catch (BleException e)
        {
            // The caller gets no connection it could disconnect again
            AddStayingUp(raced);
            return e;
        }
        raced.Release();
        return null;
    }

    /// <summary> Waits until the links nobody waits for are down; once the transport is closed, they would stay up </summary>
    public async ValueTask DisposeAsync()
    {
        while (true)
        {
            // Another link may come up meanwhile
            Task[] takeDowns;
            lock (_lock)
                takeDowns = [.. _takeDowns.Where(task => !task.IsCompleted)];
            if (takeDowns.Length == 0)
                break;
            await Task.WhenAll(takeDowns).ConfigureAwait(false);
        }
        // Given up: the last attempts are over
        HciHostConnectionDriver[] stayingUp;
        lock (_lock)
            stayingUp = [.. _stayingUp];
        foreach (HciHostConnectionDriver link in stayingUp)
            link.Release();
        _device.Host.TransportFailed -= OnTransportFailed;
        _subscription.Dispose();
    }
}
