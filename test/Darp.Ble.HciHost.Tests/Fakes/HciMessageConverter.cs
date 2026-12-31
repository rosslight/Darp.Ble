using System.Buffers.Binary;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;

namespace Darp.Ble.HciHost.Tests.Fakes;

internal sealed class HciMessageConverter : WriteOnlyJsonConverter<HciMessage>
{
    public override void Write(VerifyJsonWriter writer, HciMessage message)
    {
        writer.WriteStartObject();

        writer.WriteMember(message, message.Direction, nameof(HciMessage.Direction));
        writer.WriteMember(message, message.Type, nameof(HciMessage.Type));
        switch (message.Type)
        {
            case HciPacketType.HciCommand
                when message.PduBytes.Length >= 3 && message.PduBytes.Length >= 3 + message.PduBytes[2]:
                var opCode = (HciOpCode)BinaryPrimitives.ReadUInt16LittleEndian(message.PduBytes);
                writer.WriteMember(message, opCode, "OpCode");
                break;
            case HciPacketType.HciEvent
                when HciPacketEvent.TryReadLittleEndian(message.PduBytes, out HciPacketEvent eventPacket):
                writer.WriteMember(eventPacket, eventPacket.EventCode, nameof(eventPacket.EventCode));
                switch (eventPacket.EventCode)
                {
                    case HciEventCode.HCI_Command_Complete
                        when HciCommandCompleteEvent.TryReadLittleEndian(
                            eventPacket.DataBytes.Span,
                            out var completeEvent
                        ):
                        writer.WriteMember(
                            completeEvent,
                            completeEvent.CommandOpCode,
                            nameof(completeEvent.CommandOpCode)
                        );
                        break;
                    case HciEventCode.HCI_Command_Status
                        when HciCommandStatusEvent.TryReadLittleEndian(eventPacket.DataBytes.Span, out var statusEvent):
                        writer.WriteMember(statusEvent, statusEvent.CommandOpCode, nameof(statusEvent.CommandOpCode));
                        break;
                    case HciEventCode.HCI_LE_Meta
                        when HciLeMetaEvent.TryReadLittleEndian(eventPacket.DataBytes.Span, out var leMetaEvent):
                        writer.WriteMember(leMetaEvent, leMetaEvent.SubEventCode, nameof(leMetaEvent.SubEventCode));
                        break;
                }
                break;
            case HciPacketType.HciAclData
                when HciAclPacket.TryReadLittleEndian(message.PduBytes, out HciAclPacket aclPacket)
                    && aclPacket.PacketBoundaryFlag
                        is PacketBoundaryFlag.FirstAutoFlushable
                            or PacketBoundaryFlag.FirstNonAutoFlushable
                    && BinaryPrimitives.TryReadUInt16LittleEndian(aclPacket.DataBytes.Span, out ushort targetLength)
                    && aclPacket.DataBytes.Length == 4 + targetLength
                    && aclPacket.DataBytes.Length > 4:
                writer.WriteMember(aclPacket, (AttOpCode)aclPacket.DataBytes.Span[4], nameof(AttOpCode));
                break;
        }
        writer.WriteMember(
            message,
            Convert.ToHexString(message.PduBytes.Prepend((byte)message.Type).ToArray()),
            nameof(HciMessage.PduBytes)
        );

        writer.WriteEndObject();
    }
}
