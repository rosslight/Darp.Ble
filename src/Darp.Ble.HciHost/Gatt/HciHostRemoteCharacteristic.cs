using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Connections;

namespace Darp.Ble.HciHost.Gatt;

/// <summary> A characteristic of the peer: its value, and its descriptors behind it up to its end </summary>
internal sealed class HciHostRemoteCharacteristic(HciHostConnectionDriver connection, ushort valueHandle, BleUuid uuid)
    : HciHostRemoteAttribute(connection, valueHandle, uuid),
        IRemoteCharacteristicDriver
{
    private static readonly BleUuid CccdUuid = BleUuid.FromUInt16(0x2902);

    // Only the connection's requests, one at a time, touch these
    private IReadOnlyList<HciHostRemoteDescriptor>? _descriptors;

    // The CCCD as the last change of the notifications wrote it. Forgotten with the descriptors: the CCCD may have moved,
    // and even at the same handle a service that was added again starts with notifications off
    private HciHostRemoteDescriptor? _writtenCccd;

    public GattProperty Properties { get; private set; }

    public bool NotificationsMayBeOff => _writtenCccd is null || !Connection.Attributes.IsFound(_writtenCccd);

    public Task<byte[]> ReadAsync(GattRequest request) => Connection.ReadAsync(this, request);

    public Task WriteAsync(ReadOnlyMemory<byte> value, GattRequest request) =>
        Connection.WriteAsync(this, value, request);

    public ValueTask WriteWithoutResponseAsync(
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken,
        CancellationToken connectionClosed
    ) => Connection.WriteCommandAsync(this, value, cancellationToken, connectionClosed);

    /// <summary> A discovery found the characteristic, maybe again; its properties and descriptors may have changed </summary>
    public void Discovered(GattProperty properties)
    {
        Properties = properties;
        ForgetDescriptors();
    }

    /// <summary> The services were discovered again, so the descriptors may have changed too </summary>
    public void ForgetDescriptors()
    {
        _descriptors = null;
        _writtenCccd = null;
    }

    public async Task<IReadOnlyList<IRemoteDescriptorDriver>> DiscoverDescriptorsAsync(GattRequest request) =>
        await FindDescriptorsAsync(request).ConfigureAwait(false);

    /// <summary> Writes the CCCD; finds it first if the descriptors were not discovered yet </summary>
    public async Task SetNotificationsAsync(bool enabled, GattRequest request)
    {
        IReadOnlyList<HciHostRemoteDescriptor> descriptors = _descriptors
            ?? await FindDescriptorsAsync(request).ConfigureAwait(false);
        // The caller gave up while the CCCD was looked up: nothing was written, so this is no success
        if (request.IsAbandoned)
            throw new OperationCanceledException("Notifications were not changed; the request was abandoned");
        HciHostRemoteDescriptor cccd = descriptors.FirstOrDefault(descriptor => descriptor.Uuid == CccdUuid)
            ?? throw new GattException(
                GattErrorKind.NotFound,
                $"The characteristic {Uuid} has no client characteristic configuration descriptor"
            );
        await Connection
            .WriteAsync(cccd, enabled ? new byte[] { 0x01, 0x00 } : new byte[] { 0x00, 0x00 }, request)
            .ConfigureAwait(false);
        _writtenCccd = cccd;
    }

    /// <summary> Asks for the attributes behind the value page by page </summary>
    private async Task<IReadOnlyList<HciHostRemoteDescriptor>> FindDescriptorsAsync(GattRequest request)
    {
        var start = (ushort)(Connection.Attributes.HandleOf(this) + 1);
        ushort end = Connection.Attributes.EndOf(this);
        // A value at the last handle has nothing behind it
        if (Handle >= end)
            return [];
        IReadOnlyList<DiscoveredAttribute> attributes = await Connection
            .Client.DiscoverAsync<AttFindInformationReq, AttFindInformationRsp>(
                start,
                end,
                next => new AttFindInformationReq { StartingHandle = next, EndingHandle = end },
                page => page.InformationData.ToArray().Select(a => new DiscoveredAttribute(a.Handle, a.Handle, a.Uuid)),
                request
            )
            .ConfigureAwait(false);
        _descriptors = Connection.Attributes.Update(this, start, end, attributes, (handle, uuid) =>
            new HciHostRemoteDescriptor(Connection, handle, uuid)
        );
        return _descriptors;
    }
}
