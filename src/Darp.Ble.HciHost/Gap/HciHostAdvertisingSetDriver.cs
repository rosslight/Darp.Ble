using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost.Gap;

/// <summary> One advertising set on an advertising handle of the controller. The core serializes the calls </summary>
internal sealed class HciHostAdvertisingSetDriver(
    HciDevice device,
    byte handle,
    int maxDataLength,
    IAdvertisingSetSink sink,
    Func<int> nextRun,
    Func<HciHostAdvertisingSetDriver, CancellationToken, Task> remove,
    ILogger logger
) : IAdvertisingSetDriver
{
    private readonly int _maxDataLength = maxDataLength;

    /// <summary> The controller's handle of the set </summary>
    public byte Handle { get; } = handle;

    /// <summary> Learns when the controller stopped the set </summary>
    public IAdvertisingSetSink Sink { get; } = sink;

    /// <summary> The number of the current run, so the end of an earlier one is not taken for its end </summary>
    public int Run { get; private set; }

#pragma warning disable CA2213 // The adapter owns the device
    private readonly HciDevice _device = device;
#pragma warning restore CA2213
    private readonly byte _handle = handle;
    private readonly Func<int> _nextRun = nextRun;
    private readonly Func<HciHostAdvertisingSetDriver, CancellationToken, Task> _remove = remove;
    private readonly ILogger _logger = logger;

    // What the controller took last
    private AdvertisingData _data = AdvertisingData.Empty;
    private AdvertisingData _scanResponseData = AdvertisingData.Empty;

    // Not after a creation without an answer: such a set never advertises, and the next one on its handle configures it anew
    private bool _created;

    // Whether a start was sent and not refused; until a stop succeeds, the controller may advertise
    private bool _mayAdvertise;

    // Set before the commands that wait for the controller fail
    private bool _transportFailed;

    public BleAddress RandomAddress { get; private set; } = BleAddress.NotAvailable;

    /// <summary> Creates the set on the controller with its parameters and address </summary>
    public async Task CreateAsync(
        AdvertisingParameters parameters,
        BleAddress address,
        CancellationToken cancellationToken
    )
    {
        await SetParametersAsync(parameters, cancellationToken).ConfigureAwait(false);
        _created = true;
        await SetRandomAddressAsync(address, cancellationToken).ConfigureAwait(false);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Run = _nextRun();
        _mayAdvertise = true;
        try
        {
            await RunEnableAsync(enabled: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is BleException { NativeCode: not null } or OperationCanceledException)
        {
            // Refused, or cancelled before it was sent; after any other failure the controller may advertise
            _mayAdvertise = false;
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_mayAdvertise)
            return;
        try
        {
            await RunEnableAsync(enabled: false, cancellationToken).ConfigureAwait(false);
        }
        catch (BleException) when (_transportFailed)
        {
            // Without a transport the controller does not advertise either
        }
        _mayAdvertise = false;
    }

    /// <summary> The controller is lost, and the set with it </summary>
    public void OnTransportFailed(Exception exception)
    {
        _transportFailed = true;
        Sink.OnFailed(new BleException("The HCI transport failed while advertising", exception));
    }

    /// <summary> The data must fit the controller and one command </summary>
    public static void CheckLength(AdvertisingData data, int maxLength, string name)
    {
        int length = data.AsReadOnlyMemory().Length;
        if (length > maxLength)
        {
            throw new ArgumentOutOfRangeException(
                name,
                length,
                $"The controller takes at most {maxLength} bytes of advertising data"
            );
        }
    }

    public Task SetParametersAsync(AdvertisingParameters parameters, CancellationToken cancellationToken)
    {
        return _device.RunAsync<
            HciLeSetExtendedAdvertisingParametersV1Command,
            HciLeSetExtendedAdvertisingParametersResult
        >(
            new HciLeSetExtendedAdvertisingParametersV1Command
            {
                AdvertisingHandle = _handle,
                AdvertisingEventProperties = (ushort)parameters.Type,
                PrimaryAdvertisingIntervalMin = HciTiming.ToAdvertisingUnits(
                    parameters.MinPrimaryAdvertisingInterval,
                    nameof(parameters.MinPrimaryAdvertisingInterval)
                ),
                PrimaryAdvertisingIntervalMax = HciTiming.ToAdvertisingUnits(
                    parameters.MaxPrimaryAdvertisingInterval,
                    nameof(parameters.MaxPrimaryAdvertisingInterval)
                ),
                PrimaryAdvertisingChannelMap = (byte)parameters.PrimaryAdvertisingChannelMap,
                OwnAddressType = 0x01,
                PeerAddressType = (byte?)parameters.PeerAddress?.Type ?? 0x00,
                PeerAddress = parameters.PeerAddress?.Value.ToUInt64() ?? 0x000000000000,
                AdvertisingFilterPolicy = (byte)parameters.FilterPolicy,
                AdvertisingTxPower = (byte)parameters.AdvertisingTxPower,
                PrimaryAdvertisingPhy = (byte)parameters.PrimaryPhy,
                SecondaryAdvertisingMaxSkip = 0,
                SecondaryAdvertisingPhy = (byte)parameters.SecondaryPhy,
                AdvertisingSid = (byte)parameters.AdvertisingSId,
                ScanRequestNotificationEnable = 0,
            },
            "set the advertising parameters",
            cancellationToken
        );
    }

    public async Task SetDataAsync(AdvertisingData data, CancellationToken cancellationToken)
    {
        CheckLength(data, _maxDataLength, nameof(data));
        await ReplaceDataAsync(SendDataAsync, data, _data, cancellationToken).ConfigureAwait(false);
        _data = data;
    }

    public async Task SetScanResponseDataAsync(AdvertisingData data, CancellationToken cancellationToken)
    {
        CheckLength(data, _maxDataLength, nameof(data));
        await ReplaceDataAsync(SendScanResponseDataAsync, data, _scanResponseData, cancellationToken)
            .ConfigureAwait(false);
        _scanResponseData = data;
    }

    /// <summary> Sends new data; when that fails, puts the earlier data back </summary>
    /// <remarks>
    /// A controller that refuses data for their length discards the earlier ones too (Core Vol 4 Part E 7.8.54 and 7.8.55),
    /// and one that does not answer may have taken the new ones
    /// </remarks>
    private async Task ReplaceDataAsync(
        Func<AdvertisingData, CancellationToken, Task> send,
        AdvertisingData data,
        AdvertisingData previous,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await send(data, cancellationToken).ConfigureAwait(false);
        }
        catch (BleException) when (!_transportFailed && previous.Count > 0)
        {
            try
            {
                await send(previous, CancellationToken.None).ConfigureAwait(false);
            }
            catch (BleException e)
            {
                // The caller needs to know why the change failed
                _logger.LogAdvertisingDataLost(_handle, e);
            }
            throw;
        }
    }

    private Task SendDataAsync(AdvertisingData data, CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> bytes = data.AsReadOnlyMemory();
        return _device.RunAsync<HciLeSetExtendedAdvertisingDataCommand, HciLeSetExtendedAdvertisingDataResult>(
            new HciLeSetExtendedAdvertisingDataCommand
            {
                AdvertisingHandle = _handle,
                Operation = 0x03, // Complete extended advertising data
                FragmentPreference = 0x01, // The controller should not fragment
                AdvertisingDataLength = (byte)bytes.Length,
                AdvertisingData = bytes,
            },
            "set the advertising data",
            cancellationToken
        );
    }

    private Task SendScanResponseDataAsync(AdvertisingData data, CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> bytes = data.AsReadOnlyMemory();
        return _device.RunAsync<HciLeSetExtendedScanResponseDataCommand, HciLeSetExtendedScanResponseDataResult>(
            new HciLeSetExtendedScanResponseDataCommand
            {
                AdvertisingHandle = _handle,
                Operation = 0x03, // Complete scan response data
                FragmentPreference = 0x01, // The controller should not fragment
                ScanResponseDataLength = (byte)bytes.Length,
                ScanResponseData = bytes,
            },
            "set the scan response data",
            cancellationToken
        );
    }

    public async Task SetRandomAddressAsync(BleAddress address, CancellationToken cancellationToken)
    {
        await _device
            .RunAsync<HciLeSetAdvertisingSetRandomAddressCommand, HciLeSetAdvertisingSetRandomAddressResult>(
                new HciLeSetAdvertisingSetRandomAddressCommand
                {
                    AdvertisingHandle = _handle,
                    RandomAddress = address.Value.ToUInt64(),
                },
                "set the advertising address",
                cancellationToken
            )
            .ConfigureAwait(false);
        RandomAddress = address;
    }

    /// <summary> Removes the set from the controller; the core stopped it before </summary>
    public ValueTask DisposeAsync() => new(_remove(this, CancellationToken.None));

    /// <summary> Removes the set from the controller; can be repeated after it failed </summary>
    public async Task RemoveFromControllerAsync(CancellationToken cancellationToken)
    {
        if (!_created)
            return;
        try
        {
            try
            {
                await RunRemoveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (BleException e) when (e.NativeCode is (int)HciCommandStatus.CommandDisallowed)
            {
                // The set still advertises: stopping it failed before
                await RunEnableAsync(enabled: false, cancellationToken).ConfigureAwait(false);
                await RunRemoveAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (BleException e)
            when (_transportFailed || e.NativeCode is (int)HciCommandStatus.UnknownAdvertisingIdentifier)
        {
            // The set went with the controller, or with an earlier removal whose answer did not come
        }
    }

    private async Task RunRemoveAsync(CancellationToken cancellationToken) =>
        await _device
            .RunAsync<HciLeRemoveAdvertisingSetCommand, HciLeRemoveAdvertisingSetResult>(
                new HciLeRemoveAdvertisingSetCommand { AdvertisingHandle = _handle },
                "remove the advertising set",
                cancellationToken
            )
            .ConfigureAwait(false);

    private async Task RunEnableAsync(bool enabled, CancellationToken cancellationToken) =>
        await _device
            .RunAsync<HciLeSetExtendedAdvertisingEnableCommand, HciLeSetExtendedAdvertisingEnableResult>(
                new HciLeSetExtendedAdvertisingEnableCommand
                {
                    Enable = enabled ? (byte)0x01 : (byte)0x00,
                    NumSets = 1,
                    AdvertisingHandle = new[] { _handle },
                    Duration = new ushort[1],
                    MaxExtendedAdvertisingEvents = new byte[1],
                },
                enabled ? "start advertising" : "stop advertising",
                cancellationToken
            )
            .ConfigureAwait(false);
}
