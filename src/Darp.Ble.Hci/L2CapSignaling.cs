using System.Buffers;
using System.Buffers.Binary;
using Darp.Ble.Hci.Payload.Event;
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

    private const byte CommandReject = 0x01;
    private const byte DisconnectionRequest = 0x06;
    private const byte ConnectionParameterUpdateRequest = 0x12;
    private const byte ConnectionParameterUpdateResponse = 0x13;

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
        byte code = frame[0];
        byte identifier = frame[1];
        ReadOnlySpan<byte> data = frame[HeaderLength..];
        connection.Logger?.LogDebug(
            "Connection [0x{ConnectionHandle:X3}]: Received signalling command 0x{Code:X2} with identifier {Identifier}",
            connection.ConnectionHandle,
            code,
            identifier
        );
        if (IsResponse(code))
            return;
        if (frame.Length > Mtu)
        {
            Answer(connection, CommandReject, identifier, [SignalingMtuExceeded, Mtu]);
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
            case ConnectionParameterUpdateRequest when connection.Role is HciLeConnectionRole.Central:
                Answer(connection, ConnectionParameterUpdateResponse, identifier, [ConnectionParametersRejected]);
                break;
            // There is no such channel. The reject names this host's end first, as the request does
            case DisconnectionRequest when data.Length == 2 * sizeof(ushort):
                ushort localChannel = BinaryPrimitives.ReadUInt16LittleEndian(data);
                ushort remoteChannel = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
                Answer(connection, CommandReject, identifier, [InvalidChannel, localChannel, remoteChannel]);
                break;
            default:
                Answer(connection, CommandReject, identifier, [CommandNotUnderstood]);
                break;
        }
    }

    private static void LogMalformed(AclConnection connection, ReadOnlySpan<byte> frame)
    {
        if (connection.Logger?.IsEnabled(LogLevel.Warning) is not true)
            return;
        // The peer decides on the length of the frame, so the log gets only its start
        connection.Logger.LogWarning(
            "Connection [0x{ConnectionHandle:X3}]: Dropped a malformed signalling frame of {Length} bytes: {Start}",
            connection.ConnectionHandle,
            frame.Length,
            Convert.ToHexString(frame[..Math.Min(frame.Length, Mtu)])
        );
    }

    /// <summary> Responses are never answered, not even with a reject </summary>
    private static bool IsResponse(byte code) =>
        code
            is CommandReject
                or 0x03
                or 0x05
                or 0x07
                or 0x09
                or 0x0B
                or ConnectionParameterUpdateResponse
                or 0x15
                or 0x18
                or 0x1A;

    private static void Answer(AclConnection connection, byte code, byte identifier, ReadOnlySpan<ushort> data)
    {
        const int l2CapHeaderLength = 4;
        int dataLength = data.Length * sizeof(ushort);
        int length = l2CapHeaderLength + HeaderLength + dataLength;
        // The queue returns the array to the pool
        byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)(HeaderLength + dataLength));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), ChannelId);
        Span<byte> command = bytes.AsSpan(l2CapHeaderLength);
        command[0] = code;
        command[1] = identifier;
        BinaryPrimitives.WriteUInt16LittleEndian(command[2..], (ushort)dataLength);
        for (var i = 0; i < data.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(command[(HeaderLength + i * sizeof(ushort))..], data[i]);
        connection.AclPacketQueue.Post(connection.ConnectionHandle, bytes, length, isAnswer: true);
    }
}
