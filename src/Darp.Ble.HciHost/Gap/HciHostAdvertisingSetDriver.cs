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
    Func<HciHostAdvertisingSetDriver, CancellationToken, Task> remove,
    ILogger logger
) : IAdvertisingSetDriver
{
    private readonly int _maxDataLength = maxDataLength;

    /// <summary> The controller's handle of the set </summary>
    public byte Handle { get; } = handle;

#pragma warning disable CA2213 // The adapter owns the device
    private readonly HciDevice _device = device;
#pragma warning restore CA2213
    private readonly byte _handle = handle;
    private readonly IAdvertisingSetSink _sink = sink;
    private readonly Func<HciHostAdvertisingSetDriver, CancellationToken, Task> _remove = remove;
    private readonly ILogger _logger = logger;

    // The data the controller took last
    private readonly Dictionary<Setting, AdvertisingData> _data = new()
    {
        [Setting.Data] = AdvertisingData.Empty,
        [Setting.ScanResponse] = AdvertisingData.Empty,
    };

    // Which of them it may have discarded. It has to take them again before the set starts
    private readonly HashSet<Setting> _discarded = [];

    // Whether the controller took the set, so there is one to remove
    private bool _created;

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
        foreach (Setting setting in _discarded.ToArray())
            await PutBackAsync(setting, cancellationToken).ConfigureAwait(false);
        await RunEnableAsync(enabled: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunEnableAsync(enabled: false, cancellationToken).ConfigureAwait(false);
        }
        catch (BleException e) when (e.NativeCode is null)
        {
            // Without a status the controller is lost, and the set with it
        }
    }

    /// <summary> A central connected through the set, which stopped </summary>
    public void OnStoppedByConnection() => _sink.OnStoppedByConnection();

    /// <summary> The controller stopped the set because of an error </summary>
    public void OnFailed(BleException error) => _sink.OnFailed(error);

    /// <summary> The controller is lost, and the set with it </summary>
    public void OnTransportFailed(Exception exception) =>
        OnFailed(new BleException("The HCI transport failed while advertising", exception));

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

    public Task SetDataAsync(AdvertisingData data, CancellationToken cancellationToken) =>
        ChangeAsync(Setting.Data, data, cancellationToken);

    public Task SetScanResponseDataAsync(AdvertisingData data, CancellationToken cancellationToken) =>
        ChangeAsync(Setting.ScanResponse, data, cancellationToken);

    /// <summary> Sends new data. A controller that refuses them because they are too long discards the earlier ones too (Core Vol 4 Part E 7.8.54 and 7.8.55), so those are put back: at once, as the set may advertise, and once more before it starts when that failed </summary>
    private async Task ChangeAsync(Setting setting, AdvertisingData data, CancellationToken cancellationToken)
    {
        CheckLength(data, _maxDataLength, nameof(data));
        try
        {
            await SendAsync(setting, data, cancellationToken).ConfigureAwait(false);
        }
        catch (BleException e) when (e.NativeCode is not null && !_data[setting].AsReadOnlyMemory().IsEmpty)
        {
            _discarded.Add(setting);
            await TryPutBackAsync(setting).ConfigureAwait(false);
            throw;
        }
        _data[setting] = data;
        _discarded.Remove(setting);
    }

    private async Task PutBackAsync(Setting setting, CancellationToken cancellationToken)
    {
        await SendAsync(setting, _data[setting], cancellationToken).ConfigureAwait(false);
        _discarded.Remove(setting);
    }

    /// <summary> Puts data back after a change that failed. A failure is only logged, as the caller throws the one of the change </summary>
    private async Task TryPutBackAsync(Setting setting)
    {
        try
        {
            await PutBackAsync(setting, CancellationToken.None).ConfigureAwait(false);
        }
        catch (BleException e)
        {
            _logger.LogAdvertisingSettingNotPutBack(_handle, setting, e);
        }
    }

    /// <summary> The settings of a set that the controller may lose when it refuses new ones </summary>
    internal enum Setting
    {
        Data,
        ScanResponse,
    }

    private Task SendAsync(Setting setting, AdvertisingData data, CancellationToken cancellationToken) =>
        setting is Setting.Data
            ? SendDataAsync(data, cancellationToken)
            : SendScanResponseDataAsync(data, cancellationToken);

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
        catch (BleException e) when (e.NativeCode is null or (int)HciCommandStatus.UnknownAdvertisingIdentifier)
        {
            // The controller has no set on the handle. Without a status it is lost, and the set with it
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
