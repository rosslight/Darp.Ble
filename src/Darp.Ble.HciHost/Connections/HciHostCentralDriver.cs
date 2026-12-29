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
/// Connects to peripherals with the controller's extended create connection. Owns the link an attempt to connect waits for
/// until the attempt hands it out; the others have no owner, so the host takes them down
/// </summary>
internal sealed partial class HciHostCentralDriver : ICentralDriver, IDisposable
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

    /// <summary> Runs the attempt and takes it back when the caller cancels. Any other failure is its end, so nothing is left of it at the controller </summary>
    private async Task<HciHostConnectionDriver> ConnectAsync(
        ConnectAttempt attempt,
        BleAddress address,
        ushort interval,
        ushort supervisionTimeout,
        CancellationToken cancellationToken
    )
    {
        CommandOutcome outcome = await StartAsync(attempt, address, interval, supervisionTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (!outcome.IsAccepted)
        {
            if (!cancellationToken.IsCancellationRequested)
                throw NotStarted(outcome);
            // A command that was refused or not sent started nothing. A lost controller never told what became of it
            throw Cancelled(outcome.IsControllerLost ? NotStarted(outcome) : null, cancellationToken);
        }
        try
        {
            return await attempt
                .TakeLinkAsync(Timeout.InfiniteTimeSpan, _device.TimeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e)
            when (cancellationToken.IsCancellationRequested && e is (OperationCanceledException or BleConnectException))
        {
            throw Cancelled(await TakeBackAsync(attempt).ConfigureAwait(false), cancellationToken);
        }
    }

    /// <summary> The caller cancelled </summary>
    /// <param name="failure"> Why the controller may still connect; null when nothing is left of the attempt </param>
    /// <param name="cancellationToken"> The token of the caller </param>
    private static OperationCanceledException Cancelled(BleException? failure, CancellationToken cancellationToken) =>
        failure is null
            ? new OperationCanceledException("Connecting was cancelled", cancellationToken)
            : new OperationCanceledException(
                "Connecting was cancelled, but the controller may go on with it",
                failure,
                cancellationToken
            );

    /// <summary> Nobody waits for the attempt any more; what the controller still reports of it has no owner </summary>
    private void End(ConnectAttempt attempt)
    {
        lock (_lock)
            _attempt = null;
        // It came up right when the attempt was given up
        _ = attempt.UntakenLink?.GiveBackAsync();
    }

    [MessageSink]
    private void OnConnectionComplete(HciLeEnhancedConnectionCompleteV1Event hciEvent)
    {
        bool isUp = hciEvent.Status is HciCommandStatus.Success;
        // A link a central made to our peripheral role. Of a failed event only the status is valid
        if (isUp && hciEvent.Role is not HciLeConnectionRole.Central)
            return;
        lock (_lock)
        {
            // The controller runs one attempt at a time and answers before it reports what became of it. So what it reports
            // before it accepted this attempt is of an earlier one, which was cancelled. From a controller that reports
            // first, the host takes the link down, and the caller waits until it cancels
            ConnectAttempt? attempt = _attempt is { IsStarted: true } ? _attempt : null;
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
            // Without an owner, the host takes the link down
            if (attempt is null || !_device.TryGetConnection(hciEvent.ConnectionHandle, out AclConnection? connection))
                return;
            if (attempt.WaitsFor(hciEvent))
            {
#pragma warning disable CA2000 // Whoever takes the link from the attempt owns it
                attempt.Succeed(new HciHostConnectionDriver(connection, attempt.Sink, _logger));
#pragma warning restore CA2000
                return;
            }
            // The controller's one attempt ended with this link, so the link waited for does not come up any more
            attempt.Fail(
                new BleConnectException(
                    BleConnectErrorKind.Unreachable,
                    "The controller connected to another device than the one asked for"
                )
            );
        }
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
    private Task<CommandOutcome> StartAsync(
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
        return _device.Host.SendCommandAsync(
            command,
            link: null,
            read: null,
            onAnswered: answer => OnConnectAnswered(attempt, answer),
            cancellationToken
        );
    }

    /// <summary> On the read loop, so what the controller reports next is of this attempt </summary>
    private void OnConnectAnswered(ConnectAttempt attempt, CommandOutcome answer)
    {
        if (!answer.IsAccepted)
            return;
        lock (_lock)
            attempt.IsStarted = true;
    }

    /// <summary> The failure of an attempt the controller refused, did not answer or could not be asked for </summary>
    private static BleConnectException NotStarted(CommandOutcome outcome)
    {
        BleConnectErrorKind kind = outcome switch
        {
            {
                Result: CommandResult.Refused,
                Status: HciCommandStatus.CommandDisallowed or HciCommandStatus.ConnectionAlreadyExists
            } => BleConnectErrorKind.Busy,
            { Result: CommandResult.Refused } => BleConnectErrorKind.Rejected,
            { Result: CommandResult.Unanswered, Cause: TimeoutException } => BleConnectErrorKind.TimedOut,
            _ => BleConnectErrorKind.Unreachable,
        };
        Exception failure = outcome.ToException(CancellationToken.None);
        return new BleConnectException(
            kind,
            $"The controller could not connect: {failure.Message}",
            outcome.Result is CommandResult.Refused ? (int)outcome.Status : null,
            failure
        );
    }

    /// <summary> Takes back an attempt the controller accepted and the caller gave up: cancels it at the controller; a link that came up meanwhile is taken down again </summary>
    /// <returns> Why the controller may still connect; null when nothing is left of the attempt </returns>
    private async Task<BleException?> TakeBackAsync(ConnectAttempt attempt)
    {
        if (!attempt.HasEnded)
        {
            // Whatever the answer is, the end of the attempt decides. With Command Disallowed it ended meanwhile, and its
            // event is on the way
            await _device
                .Host.RunCommandAsync<HciLeCreateConnectionCancelCommand, HciStatusResult>(
                    default,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        try
        {
            HciHostConnectionDriver raced = await attempt
                .TakeLinkAsync(_device.Settings.CommandTimeout, _device.TimeProvider, CancellationToken.None)
                .ConfigureAwait(false);
            // The caller gets no connection it could disconnect
            await raced.GiveBackAsync().ConfigureAwait(false);
            return null;
        }
        catch (BleConnectException e)
        {
            // Only the loss of the controller has a cause: it is why nobody knows whether the attempt ended there
            return e.InnerException is null ? null : e;
        }
        catch (TimeoutException e)
        {
            return new BleException(
                "The controller did not report the end of the cancelled attempt",
                isTransient: true,
                nativeCode: null,
                e
            );
        }
    }

    public void Dispose()
    {
        _device.Host.TransportFailed -= OnTransportFailed;
        _subscription.Dispose();
    }
}
