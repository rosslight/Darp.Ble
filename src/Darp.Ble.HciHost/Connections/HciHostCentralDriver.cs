using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci;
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
            try
            {
                await StartAsync(address, interval, supervisionTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (BleConnectException e) when (cancellationToken.IsCancellationRequested)
            {
                // Refused, nothing is left of the attempt; otherwise the controller may have started it
                if (e.NativeCode is null)
                    await CancelAsync(attempt, cancellationToken).ConfigureAwait(false);
                throw new OperationCanceledException("Connecting was cancelled", cancellationToken);
            }
            try
            {
                return await attempt.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await CancelAsync(attempt, cancellationToken).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _attempts.Release();
        }
    }

    /// <summary> Asks the controller to connect </summary>
    /// <exception cref="BleConnectException"> The controller refused, did not answer or could not be asked </exception>
    private async Task StartAsync(
        BleAddress address,
        ushort interval,
        ushort supervisionTimeout,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await _device
                .StartAsync(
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
                    "connect",
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (BleException e)
        {
            BleConnectErrorKind kind = e switch
            {
                {
                    NativeCode: (int)HciCommandStatus.CommandDisallowed or (int)HciCommandStatus.ConnectionAlreadyExists
                } => BleConnectErrorKind.Busy,
                { NativeCode: not null } => BleConnectErrorKind.Rejected,
                { InnerException: TimeoutException } => BleConnectErrorKind.TimedOut,
                _ => BleConnectErrorKind.Unreachable,
            };
            throw new BleConnectException(kind, e.Message, e.NativeCode, e.InnerException);
        }
    }

    /// <summary> Takes the attempt back after the caller cancelled it </summary>
    /// <exception cref="OperationCanceledException"> Something may be left of the attempt; the inner exception says why </exception>
    private async Task CancelAsync(ConnectAttempt attempt, CancellationToken cancellationToken)
    {
        if (await TryCancelAsync(attempt).ConfigureAwait(false) is { } failure)
        {
            throw new OperationCanceledException(
                "Connecting was cancelled, but the controller may go on with it",
                failure,
                cancellationToken
            );
        }
    }

    /// <summary> Cancels the attempt at the controller; a link that came up meanwhile is taken down again </summary>
    /// <returns> Why the controller may still connect or keep the link; null when nothing is left of the attempt </returns>
    private async Task<BleException?> TryCancelAsync(ConnectAttempt attempt)
    {
        BleException? failure = null;
        try
        {
            await _device
                .RunAsync<HciLeCreateConnectionCancelCommand, HciLeCreateConnectionCancelResult>(
                    default,
                    "cancel connecting",
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        catch (BleException e) when (e.NativeCode is (int)HciCommandStatus.CommandDisallowed)
        {
            // The attempt ended meanwhile, and its event is on the way
        }
        catch (BleException e)
        {
            // The controller may go on connecting, so the end of the attempt decides
            failure = e;
        }
        HciHostConnectionDriver raced;
        try
        {
            raced = await attempt
                .Task.WaitAsync(_device.Settings.CommandTimeout, _device.TimeProvider, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or BleConnectException)
        {
            return null;
        }
        catch (TimeoutException e)
        {
            return failure
                ?? new BleException(
                    "The controller did not report the end of the cancelled attempt",
                    isTransient: true,
                    nativeCode: null,
                    e
                );
        }
        try
        {
            await raced.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (BleException e)
        {
            return e;
        }
    }
}
