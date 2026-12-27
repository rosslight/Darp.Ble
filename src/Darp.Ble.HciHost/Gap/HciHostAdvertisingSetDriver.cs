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

    /// <summary> The number of the current run, so the end of an earlier one is not taken for its end </summary>
    public int Run { get; private set; }

#pragma warning disable CA2213 // The adapter owns the device
    private readonly HciDevice _device = device;
#pragma warning restore CA2213
    private readonly byte _handle = handle;
    private readonly IAdvertisingSetSink _sink = sink;
    private readonly Func<int> _nextRun = nextRun;
    private readonly Func<HciHostAdvertisingSetDriver, CancellationToken, Task> _remove = remove;
    private readonly ILogger _logger = logger;

    // Guards the run and the field below: the read loop reports the end of a run while the app starts the next one
    private readonly Lock _lock = new();

    // Whether the end of the set was reported since the last start began. The core then counts the set as stopped
    private bool _hasEnded;

    // What the controller took last; the address is below
    private AdvertisingParameters? _parameters;
    private AdvertisingData _data = AdvertisingData.Empty;
    private AdvertisingData _scanResponseData = AdvertisingData.Empty;

    // How to put back the settings the controller may not hold any more. It has to take them before the set starts again
    private readonly SortedDictionary<Setting, Func<CancellationToken, Task>> _putBacks = [];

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
        lock (_lock)
            _hasEnded = false;
        foreach (Setting setting in _putBacks.Keys.ToArray())
            await PutBackAsync(setting, cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            // The end of the earlier run was reported late, while a setting was put back: it ends this start too
            if (_hasEnded)
                return;
            Run = _nextRun();
        }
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

    /// <summary> A central connected through the set, which stopped </summary>
    /// <param name="link"> The link to the central </param>
    /// <param name="lastRun"> The last run the link can have come through </param>
    public void OnStoppedByConnection(ICentralConnectionDriver link, int lastRun)
    {
        lock (_lock)
        {
            // The app may have stopped and started the set since the link came up; the new run goes on
            if (Run > lastRun)
                return;
            _hasEnded = true;
        }
        _sink.OnStoppedByConnection(link);
    }

    /// <summary> The controller stopped the set because of an error </summary>
    public void OnFailed(BleException error)
    {
        lock (_lock)
            _hasEnded = true;
        _sink.OnFailed(error);
    }

    /// <summary> The controller is lost, and the set with it </summary>
    public void OnTransportFailed(Exception exception)
    {
        _transportFailed = true;
        OnFailed(new BleException("The HCI transport failed while advertising", exception));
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

    public async Task SetParametersAsync(AdvertisingParameters parameters, CancellationToken cancellationToken)
    {
        await ChangeAsync(SendParametersAsync, parameters, _parameters, Setting.Parameters, cancellationToken)
            .ConfigureAwait(false);
        _parameters = parameters;
    }

    private Task SendParametersAsync(AdvertisingParameters parameters, CancellationToken cancellationToken)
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
        await ChangeAsync(
                SendDataAsync,
                data,
                _data,
                Setting.Data,
                cancellationToken,
                discardsWhenRefused: !_data.AsReadOnlyMemory().IsEmpty
            )
            .ConfigureAwait(false);
        _data = data;
    }

    public async Task SetScanResponseDataAsync(AdvertisingData data, CancellationToken cancellationToken)
    {
        CheckLength(data, _maxDataLength, nameof(data));
        await ChangeAsync(
                SendScanResponseDataAsync,
                data,
                _scanResponseData,
                Setting.ScanResponse,
                cancellationToken,
                discardsWhenRefused: !_scanResponseData.AsReadOnlyMemory().IsEmpty
            )
            .ConfigureAwait(false);
        _scanResponseData = data;
    }

    /// <summary> Sends a new setting. When that fails and the controller may not hold the earlier one any more, that has to be put back: at once while the set may advertise, else before it starts </summary>
    /// <remarks>
    /// A controller that does not answer may have taken the new one. One that refuses keeps the earlier one, except for
    /// data: when they are too long, it discards the earlier ones too (Core Vol 4 Part E 7.8.54 and 7.8.55)
    /// </remarks>
    private async Task ChangeAsync<T>(
        Func<T, CancellationToken, Task> send,
        T value,
        T? previous,
        Setting setting,
        CancellationToken cancellationToken,
        bool discardsWhenRefused = false
    )
        where T : class
    {
        try
        {
            await send(value, cancellationToken).ConfigureAwait(false);
            _putBacks.Remove(setting);
        }
        catch (BleException e) when (previous is not null && (e.NativeCode is null || discardsWhenRefused))
        {
            _putBacks[setting] = token => send(previous, token);
            if (_mayAdvertise && !_transportFailed)
                await TryPutBackAsync(setting).ConfigureAwait(false);
            throw;
        }
    }

    private async Task PutBackAsync(Setting setting, CancellationToken cancellationToken)
    {
        await _putBacks[setting](cancellationToken).ConfigureAwait(false);
        _putBacks.Remove(setting);
    }

    /// <summary> Puts a setting back for a set that may advertise. A failure is only logged, as the caller throws the one of the change </summary>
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

    /// <summary> The settings of a set, in the order they are put back: which data the controller takes depends on the parameters </summary>
    internal enum Setting
    {
        Parameters,
        Address,
        Data,
        ScanResponse,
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
        // Right after its creation, the set has no address to put back
        BleAddress? previous = RandomAddress == BleAddress.NotAvailable ? null : RandomAddress;
        await ChangeAsync(SendRandomAddressAsync, address, previous, Setting.Address, cancellationToken)
            .ConfigureAwait(false);
        RandomAddress = address;
    }

    private Task SendRandomAddressAsync(BleAddress address, CancellationToken cancellationToken) =>
        _device.RunAsync<HciLeSetAdvertisingSetRandomAddressCommand, HciLeSetAdvertisingSetRandomAddressResult>(
            new HciLeSetAdvertisingSetRandomAddressCommand
            {
                AdvertisingHandle = _handle,
                RandomAddress = address.Value.ToUInt64(),
            },
            "set the advertising address",
            cancellationToken
        );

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
