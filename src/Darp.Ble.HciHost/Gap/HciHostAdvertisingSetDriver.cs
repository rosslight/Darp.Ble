using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;

namespace Darp.Ble.HciHost.Gap;

/// <summary> One advertising set on an advertising handle of the controller. The core serializes the calls </summary>
internal sealed class HciHostAdvertisingSetDriver(
    HciDevice device,
    byte handle,
    int maxDataLength,
    IAdvertisingSetSink sink,
    Action<byte> freeHandle
) : IAdvertisingSetDriver
{
    // Legacy advertising carries at most 31 bytes (Core Vol 4 Part E 7.8.54 and 7.8.55)
    private const int MaxLegacyDataLength = 31;

    private readonly int _maxDataLength = maxDataLength;

    /// <summary> The controller's handle of the set </summary>
    public byte Handle { get; } = handle;

#pragma warning disable CA2213 // The adapter owns the device
    private readonly HciDevice _device = device;
#pragma warning restore CA2213
    private readonly IAdvertisingSetSink _sink = sink;
    private readonly Action<byte> _freeHandle = freeHandle;

    // The type the controller took last, which limits the data
    private BleEventType _type;

    public BleAddress RandomAddress { get; private set; } = BleAddress.NotAvailable;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        CommandOutcome outcome = await EnableAsync(enabled: true, cancellationToken).ConfigureAwait(false);
        outcome.ThrowIfFailed("start advertising", cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        CommandOutcome outcome = await EnableAsync(enabled: false, cancellationToken).ConfigureAwait(false);
        // A lost controller took the set with it
        if (!outcome.IsControllerLost)
            outcome.ThrowIfFailed("stop advertising", cancellationToken);
    }

    /// <summary> A central connected through the set, which stopped </summary>
    public void OnStoppedByConnection() => _sink.OnStoppedByConnection();

    /// <summary> The controller stopped the set because of an error </summary>
    public void OnFailed(BleException error) => _sink.OnFailed(error);

    /// <summary> The controller is lost, and the set with it </summary>
    public void OnTransportFailed(Exception exception) =>
        OnFailed(new BleException("The HCI transport failed while advertising", exception));

    /// <summary> The data must fit the type of the set, the controller and one command </summary>
    public static void CheckLength(AdvertisingData data, BleEventType type, int maxLength, string name)
    {
        if (type.HasFlag(BleEventType.Legacy))
            maxLength = Math.Min(maxLength, MaxLegacyDataLength);
        int length = data.AsReadOnlyMemory().Length;
        if (length > maxLength)
        {
            throw new ArgumentOutOfRangeException(
                name,
                length,
                $"An advertising set of the type {type} takes at most {maxLength} bytes of data on this controller"
            );
        }
    }

    /// <summary> Sets the parameters, and creates the set when the controller does not have it yet </summary>
    public async Task SetParametersAsync(AdvertisingParameters parameters, CancellationToken cancellationToken)
    {
        await _device
            .Host.RunAsync<HciLeSetExtendedAdvertisingParametersV1Command, HciLeSetExtendedAdvertisingParametersResult>(
                new HciLeSetExtendedAdvertisingParametersV1Command
                {
                    AdvertisingHandle = Handle,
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
            )
            .ConfigureAwait(false);
        _type = parameters.Type;
    }

    public Task SetDataAsync(AdvertisingData data, CancellationToken cancellationToken)
    {
        CheckLength(data, _type, _maxDataLength, nameof(data));
        ReadOnlyMemory<byte> bytes = data.AsReadOnlyMemory();
        return _device.Host.RunAsync<HciLeSetExtendedAdvertisingDataCommand, HciStatusResult>(
            new HciLeSetExtendedAdvertisingDataCommand
            {
                AdvertisingHandle = Handle,
                Operation = 0x03, // Complete extended advertising data
                FragmentPreference = 0x01, // The controller should not fragment
                AdvertisingDataLength = (byte)bytes.Length,
                AdvertisingData = bytes,
            },
            "set the advertising data",
            cancellationToken
        );
    }

    public Task SetScanResponseDataAsync(AdvertisingData data, CancellationToken cancellationToken)
    {
        CheckLength(data, _type, _maxDataLength, nameof(data));
        ReadOnlyMemory<byte> bytes = data.AsReadOnlyMemory();
        return _device.Host.RunAsync<HciLeSetExtendedScanResponseDataCommand, HciStatusResult>(
            new HciLeSetExtendedScanResponseDataCommand
            {
                AdvertisingHandle = Handle,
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
            .Host.RunAsync<HciLeSetAdvertisingSetRandomAddressCommand, HciStatusResult>(
                new HciLeSetAdvertisingSetRandomAddressCommand
                {
                    AdvertisingHandle = Handle,
                    RandomAddress = address.Value.ToUInt64(),
                },
                "set the advertising address",
                cancellationToken
            )
            .ConfigureAwait(false);
        RandomAddress = address;
    }

    /// <summary> Removes the set from the controller; the core stopped it before </summary>
    /// <remarks> Assumes that the controller removes it: the handle is free either way, and the next set takes it over </remarks>
    public async ValueTask DisposeAsync()
    {
        try
        {
            (CommandOutcome outcome, _) = await _device
                .Host.RunCommandAsync<HciLeRemoveAdvertisingSetCommand, HciStatusResult>(
                    new HciLeRemoveAdvertisingSetCommand { AdvertisingHandle = Handle },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            // The controller has no set on the handle, e.g. as it refused to create it, or it is lost, and the set with it
            if (!outcome.IsControllerLost && !outcome.IsRefusedWith(HciCommandStatus.UnknownAdvertisingIdentifier))
                outcome.ThrowIfFailed("remove the advertising set", CancellationToken.None);
        }
        finally
        {
            _freeHandle(Handle);
        }
    }

    private async Task<CommandOutcome> EnableAsync(bool enabled, CancellationToken cancellationToken)
    {
        (CommandOutcome outcome, _) = await _device
            .Host.RunCommandAsync<HciLeSetExtendedAdvertisingEnableCommand, HciStatusResult>(
                new HciLeSetExtendedAdvertisingEnableCommand
                {
                    Enable = enabled ? (byte)0x01 : (byte)0x00,
                    NumSets = 1,
                    AdvertisingHandle = new[] { Handle },
                    Duration = new ushort[1],
                    MaxExtendedAdvertisingEvents = new byte[1],
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return outcome;
    }
}
