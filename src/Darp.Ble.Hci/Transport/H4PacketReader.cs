using System.Buffers.Binary;
using Darp.Ble.Hci.Package;
using HciPacketInfo = (int HeaderLength, int PayloadLengthOffset, int PayloadLengthSize);

namespace Darp.Ble.Hci.Transport;

/// <summary> Cuts the HCI packets out of a stream of bytes in the UART (H4) format: a type byte, the header, the payload </summary>
/// <seealso href="https://www.bluetooth.com/wp-content/uploads/Files/Specification/HTML/Core-60/out/en/host-controller-interface/uart-transport-layer.html"/>
/// <param name="stream"> The bytes from the controller. The caller closes it </param>
internal sealed class H4PacketReader(Stream stream)
{
    // Many packets long, because each read may be slow however little it returns: the serial port of .NET needs about 1 ms
    // for one on Linux
    private const int BufferSize = 16 * 1024;

    private readonly Stream _stream = stream;
    private readonly byte[] _buffer = new byte[BufferSize];

    /// <summary> Reads packets until the token is cancelled or something fails </summary>
    /// <param name="onReceived"> Called for one packet after the other; the packet is valid until it returns </param>
    /// <param name="cancellationToken"> Ends the reading. No packet is handed over afterwards </param>
    /// <exception cref="EndOfStreamException"> The stream ended </exception>
    /// <exception cref="InvalidH4PacketTypeException"> No packet starts where one has to, so the ones after it cannot be found </exception>
    public async Task RunAsync(Action<HciPacket> onReceived, CancellationToken cancellationToken)
    {
        var count = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            // There is always room, as less than one packet is left over
            int read = await _stream.ReadAsync(_buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("The controller closed the connection");
            count += read;

            var start = 0;
            while (
                !cancellationToken.IsCancellationRequested
                && TryReadPacket(_buffer.AsSpan(start..count), out HciPacket packet)
            )
            {
                start += 1 + packet.Pdu.Length;
                onReceived(packet);
            }
            _buffer.AsSpan(start..count).CopyTo(_buffer);
            count -= start;
        }
    }

    /// <summary> Reads the packet at the start of the bytes </summary>
    /// <returns> False, when more bytes are needed </returns>
    private static bool TryReadPacket(ReadOnlySpan<byte> bytes, out HciPacket packet)
    {
        packet = default;
        if (bytes.IsEmpty)
            return false;
        var type = (HciPacketType)bytes[0];
        bytes = bytes[1..];
        HciPacketInfo info = type switch
        {
            HciPacketType.HciEvent => Constants.HciEventPacketInfo,
            HciPacketType.HciAclData => Constants.HciAclPacketInfo,
            // Only a controller receives commands. The other types are not supported yet
            _ => throw new InvalidH4PacketTypeException(type, bytes),
        };
        if (bytes.Length < info.HeaderLength)
            return false;
        int payloadLength = info.PayloadLengthSize switch
        {
            1 => bytes[info.PayloadLengthOffset],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes[info.PayloadLengthOffset..]),
            _ => throw new InvalidOperationException("Invalid type config. Only sizes of 1 or 2 are allowed"),
        };
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payloadLength, Constants.HciPacketMaxPayloadLength);
        int length = info.HeaderLength + payloadLength;
        if (bytes.Length < length)
            return false;
        packet = new HciPacket(type, bytes[..length]);
        return true;
    }
}
