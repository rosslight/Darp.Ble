using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Gap;

namespace Darp.Ble.HciHost.Connections;

/// <summary> Connects to peripherals with the controller's extended create connection </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Reliability",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The semaphore never creates its wait handle"
)]
internal sealed class HciHostCentralDriver(HciDevice device, HciHostObserverDriver observer) : ICentralDriver
{
    private static readonly TimeSpan MinSupervisionTimeout = TimeSpan.FromMilliseconds(720);

    private readonly HciDevice _device = device;
    private readonly HciHostObserverDriver _observer = observer;

    // The controller initiates one connection at a time; further attempts wait for their turn.
    // Without its wait handle the semaphore holds nothing to dispose
#pragma warning disable CA2213
    private readonly SemaphoreSlim _attempts = new(1, 1);
#pragma warning restore CA2213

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
            using var attempt = new ConnectAttempt(_device, sink, address);
            HciCommandStatus status = await StartAsync(address, interval, supervisionTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (status is not HciCommandStatus.Success)
            {
                throw new BleConnectException(
                    status is HciCommandStatus.CommandDisallowed or HciCommandStatus.ConnectionAlreadyExists
                        ? BleConnectErrorKind.Busy
                        : BleConnectErrorKind.Rejected,
                    $"The controller refused to connect: {status}",
                    (int)status
                );
            }
            try
            {
                return await attempt.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await CancelAsync(attempt).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _attempts.Release();
        }
    }

    /// <summary> Asks the controller to connect; a broken or silent controller is a connect error </summary>
    private async Task<HciCommandStatus> StartAsync(
        BleAddress address,
        ushort interval,
        ushort supervisionTimeout,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await _device
                .Host.QueryCommandStatusAsync(
                    new HciLeExtendedCreateConnectionV1Command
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
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (TimeoutException e)
        {
            throw new BleConnectException(
                BleConnectErrorKind.TimedOut,
                "The controller did not answer the connect command",
                innerException: e
            );
        }
        catch (Hci.Exceptions.HciException e)
        {
            throw new BleConnectException(
                BleConnectErrorKind.Unreachable,
                "The controller could not start connecting",
                innerException: e
            );
        }
    }

    /// <summary> Cancels the attempt at the controller; a link that came up meanwhile is taken down again </summary>
    private async Task CancelAsync(ConnectAttempt attempt)
    {
        try
        {
            await _device
                .Host.QueryCommandCompletionAsync<
                    HciLeCreateConnectionCancelCommand,
                    HciLeCreateConnectionCancelResult
                >(default, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (HciCommandFailedException e) when (e.Status is HciCommandStatus.CommandDisallowed)
        {
            // The attempt ended meanwhile, and its event is on the way
        }
        catch (HciCommandFailedException e)
        {
            throw new BleConnectException(
                BleConnectErrorKind.Rejected,
                $"The controller could not cancel connecting: {e.Status}",
                (int)e.Status,
                e
            );
        }
        finally
        {
            // Also after a refusal: the controller may go on connecting
            await TakeDownRacedLinkAsync(attempt).ConfigureAwait(false);
        }
    }

    /// <summary> Waits for the end of a cancelled attempt and takes its link down if it came up </summary>
    private async Task TakeDownRacedLinkAsync(ConnectAttempt attempt)
    {
        HciHostConnectionDriver? raced;
        try
        {
            raced = await attempt
                .Task.WaitAsync(_device.Settings.CommandTimeout, _device.TimeProvider, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or BleConnectException or TimeoutException)
        {
            return;
        }
        try
        {
            await raced.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is BleException or Hci.Exceptions.HciException or TimeoutException)
        {
            // The controller did not take the link down; the caller cancelled and gets that
        }
    }
}
