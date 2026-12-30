using System.Buffers;
using System.Buffers.Binary;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.L2Cap;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci;

/// <summary>
/// Answers the commands a peer sends on the LE signalling channel (Core Vol 3 Part A 4). This host sends no requests
/// there and opens no channels, so every request is rejected and every response is one it never asked for
/// </summary>
internal static class L2CapSignaling
{
    public const ushort ChannelId = 0x0005;

    // The longest frame this host accepts on the channel, the minimum every LE host supports
    private const ushort Mtu = 23;

    // Code, identifier and data length
    private const int HeaderLength = 4;

    private const ushort CommandNotUnderstood = 0x0000;
    private const ushort SignalingMtuExceeded = 0x0001;
    private const ushort InvalidChannel = 0x0002;
    private const ushort ConnectionParametersRejected = 0x0001;

    public static void OnFrame(AclConnection connection, ReadOnlySpan<byte> frame)
    {
        // The identifier 0 is invalid
        if (frame.Length < HeaderLength || frame[1] == 0)
        {
            LogMalformed(connection, frame);
            return;
        }
        var code = (L2CapSignalingCode)frame[0];
        byte identifier = frame[1];
        ReadOnlySpan<byte> data = frame[HeaderLength..];
        connection.Logger?.LogSignalingPacketTransmission(
            "Controller",
            "Host",
            connection.ConnectionHandle,
            code,
            identifier
        );
        if (IsResponse(code))
            return;
        if (frame.Length > Mtu)
        {
            Reject(connection, identifier, [SignalingMtuExceeded, Mtu]);
            return;
        }
        // One command fills the frame
        if (BinaryPrimitives.ReadUInt16LittleEndian(frame[2..]) != data.Length)
        {
            LogMalformed(connection, frame);
            return;
        }
        switch (code)
        {
            // The app chose the connection interval and has no say in a change, so it stays. Only a peripheral may ask
            case L2CapSignalingCode.L2CAP_CONNECTION_PARAMETER_UPDATE_REQ
                when connection.Role is HciLeConnectionRole.Central:
                Answer(
                    connection,
                    L2CapSignalingCode.L2CAP_CONNECTION_PARAMETER_UPDATE_RSP,
                    identifier,
                    [ConnectionParametersRejected]
                );
                break;
            // There is no such channel. The reject names this host's end first, as the request does
            case L2CapSignalingCode.L2CAP_DISCONNECTION_REQ when data.Length == 2 * sizeof(ushort):
                ushort localChannel = BinaryPrimitives.ReadUInt16LittleEndian(data);
                ushort remoteChannel = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
                Reject(connection, identifier, [InvalidChannel, localChannel, remoteChannel]);
                break;
            default:
                Reject(connection, identifier, [CommandNotUnderstood]);
                break;
        }
    }

    private static void LogMalformed(AclConnection connection, ReadOnlySpan<byte> frame)
    {
        if (connection.Logger?.IsEnabled(LogLevel.Warning) is not true)
            return;
        // The peer decides on the length of the frame, so the log gets only its start
        connection.Logger.LogMalformedSignalingFrameDropped(
            connection.ConnectionHandle,
            frame.Length,
            connection.Device.Settings.Shown(Convert.ToHexString(frame[..Math.Min(frame.Length, Mtu)]))
        );
    }

    /// <summary> Responses are never answered, not even with a reject </summary>
    private static bool IsResponse(L2CapSignalingCode code) =>
        code
            is L2CapSignalingCode.L2CAP_COMMAND_REJECT_RSP
                or L2CapSignalingCode.L2CAP_CONNECTION_RSP
                or L2CapSignalingCode.L2CAP_CONFIGURATION_RSP
                or L2CapSignalingCode.L2CAP_DISCONNECTION_RSP
                or L2CapSignalingCode.L2CAP_ECHO_RSP
                or L2CapSignalingCode.L2CAP_INFORMATION_RSP
                or L2CapSignalingCode.L2CAP_CONNECTION_PARAMETER_UPDATE_RSP
                or L2CapSignalingCode.L2CAP_LE_CREDIT_BASED_CONNECTION_RSP
                or L2CapSignalingCode.L2CAP_CREDIT_BASED_CONNECTION_RSP
                or L2CapSignalingCode.L2CAP_CREDIT_BASED_RECONFIGURE_RSP;

    private static void Reject(AclConnection connection, byte identifier, ReadOnlySpan<ushort> reasonAndData) =>
        Answer(connection, L2CapSignalingCode.L2CAP_COMMAND_REJECT_RSP, identifier, reasonAndData);

    private static void Answer(
        AclConnection connection,
        L2CapSignalingCode code,
        byte identifier,
        ReadOnlySpan<ushort> data
    )
    {
        const int l2CapHeaderLength = 4;
        int dataLength = data.Length * sizeof(ushort);
        int length = l2CapHeaderLength + HeaderLength + dataLength;
        // The queue returns the array to the pool
        byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)(HeaderLength + dataLength));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), ChannelId);
        Span<byte> command = bytes.AsSpan(l2CapHeaderLength);
        command[0] = (byte)code;
        command[1] = identifier;
        BinaryPrimitives.WriteUInt16LittleEndian(command[2..], (ushort)dataLength);
        for (var i = 0; i < data.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(command[(HeaderLength + i * sizeof(ushort))..], data[i]);
        connection.Logger?.LogSignalingPacketTransmission(
            "Host",
            "Controller",
            connection.ConnectionHandle,
            code,
            identifier
        );
        connection.AclPacketQueue.Post(connection.Link, bytes, length, isAnswer: true);
    }
}
