using System.Buffers.Binary;
using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Connections;

namespace Darp.Ble.HciHost.Gatt;

/// <summary> A primary service of the peer, between its declaration and its last attribute </summary>
internal sealed class HciHostRemoteService(HciHostConnectionDriver connection, ushort handle, BleUuid uuid)
    : HciHostRemoteAttribute(connection, handle, uuid),
        IRemoteServiceDriver
{
    /// <summary> Reads the characteristic declarations page by page </summary>
    public async Task<IReadOnlyList<IRemoteCharacteristicDriver>> DiscoverCharacteristicsAsync(GattRequest request)
    {
        ushort start = Connection.Attributes.HandleOf(this);
        ushort end = Connection.Attributes.EndOf(this);
        IReadOnlyList<DiscoveredAttribute> declarations = await Connection
            .Client.DiscoverAsync<AttReadByTypeReq<ushort>, AttReadByTypeRsp>(
                start,
                end,
                next => new AttReadByTypeReq<ushort>
                {
                    StartingHandle = next,
                    EndingHandle = end,
                    AttributeType = 0x2803,
                },
                page => page.AttributeDataList.Select(a => new DiscoveredAttribute(a.Handle, a.Handle, a.Value)),
                request
            )
            .ConfigureAwait(false);
        // Checked before any characteristic changes, so a failed discovery leaves the known ones as they are
        var values = new DiscoveredAttribute[declarations.Count];
        for (var i = 0; i < declarations.Count; i++)
        {
            // A characteristic ends before the next declaration
            ushort endHandle = i + 1 < declarations.Count ? (ushort)(declarations[i + 1].Handle - 1) : end;
            values[i] = ReadDeclaration(declarations[i], endHandle);
        }
        HciHostRemoteCharacteristic[] characteristics = Connection.Attributes.Update(
            this,
            start,
            end,
            values,
            (handle, uuid) => new HciHostRemoteCharacteristic(Connection, handle, uuid)
        );
        for (var i = 0; i < characteristics.Length; i++)
            characteristics[i].Discovered((GattProperty)declarations[i].Value.Span[0]);
        return characteristics;
    }

    /// <summary> The value a declaration announces: properties (1), the value's handle (2) and its UUID as ATT sends it </summary>
    /// <remarks> A value outside of its characteristic would make this one use the value and the descriptors of another </remarks>
    private static DiscoveredAttribute ReadDeclaration(DiscoveredAttribute declaration, ushort endHandle)
    {
        ReadOnlyMemory<byte> bytes = declaration.Value;
        if (bytes.Length is not (3 + 2 or 3 + 16))
        {
            throw AttClient.MalformedAnswer(
                AttOpCode.ATT_READ_BY_TYPE_REQ,
                $"a characteristic declaration of {bytes.Length} bytes"
            );
        }
        ushort valueHandle = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Span[1..]);
        if (valueHandle <= declaration.Handle || valueHandle > endHandle)
        {
            throw AttClient.MalformedAnswer(
                AttOpCode.ATT_READ_BY_TYPE_REQ,
                $"the characteristic from 0x{declaration.Handle:X4} to 0x{endHandle:X4} has its value at 0x{valueHandle:X4}"
            );
        }
        return new DiscoveredAttribute(valueHandle, endHandle, bytes[3..]);
    }
}
