using System.Buffers.Binary;
using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Connections;

namespace Darp.Ble.HciHost.Gatt;

/// <summary> A primary service of the peer, between its declaration and its last attribute </summary>
internal sealed class HciHostRemoteService(HciHostConnectionDriver connection, BleUuid uuid, ushort start, ushort end)
    : IRemoteServiceDriver
{
    private readonly HciHostConnectionDriver _connection = connection;
    private readonly ushort _start = start;
    private readonly ushort _end = end;

    public BleUuid Uuid { get; } = uuid;

    /// <summary> Reads the characteristic declarations page by page </summary>
    public async Task<IReadOnlyList<IRemoteCharacteristicDriver>> DiscoverCharacteristicsAsync(GattRequest request)
    {
        IReadOnlyList<DiscoveredAttribute> declarations = await _connection
            .Client.DiscoverAsync<AttReadByTypeReq<ushort>, AttReadByTypeRsp>(
                _start,
                _end,
                start => new AttReadByTypeReq<ushort>
                {
                    StartingHandle = start,
                    EndingHandle = _end,
                    AttributeType = 0x2803,
                },
                page => page.AttributeDataList.Select(a => new DiscoveredAttribute(a.Handle, a.Handle, a.Value)),
                request
            )
            .ConfigureAwait(false);
        // Properties (1), value handle (2) and a UUID as ATT sends it. Checked before any characteristic changes, so a
        // failed discovery leaves the known ones as they are
        foreach (DiscoveredAttribute declaration in declarations)
        {
            if (declaration.Value.Length is not (3 + 2 or 3 + 16))
            {
                throw AttClient.MalformedAnswer(
                    AttOpCode.ATT_READ_BY_TYPE_REQ,
                    $"a characteristic declaration of {declaration.Value.Length} bytes"
                );
            }
        }
        var characteristics = new IRemoteCharacteristicDriver[declarations.Count];
        for (var i = 0; i < declarations.Count; i++)
        {
            ReadOnlySpan<byte> declaration = declarations[i].Value.Span;
            // A characteristic's descriptors end before the next declaration
            ushort endHandle = i + 1 < declarations.Count ? (ushort)(declarations[i + 1].Handle - 1) : _end;
            characteristics[i] = _connection.GetCharacteristic(
                BinaryPrimitives.ReadUInt16LittleEndian(declaration[1..]),
                endHandle,
                BleUuid.Read(declaration[3..]),
                (GattProperty)declaration[0]
            );
        }
        return characteristics;
    }
}
