using System.Buffers.Binary;
using System.Threading.Channels;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.Hci.Transport;
using Shouldly;

namespace Darp.Ble.Hci.Tests.Transport;

/// <summary> The host on the serial transport </summary>
public sealed class RefusedCommandTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACommandThatCannotBeEncoded_FailsAlone_AndTheNextOneIsAnswered()
    {
        var port = new MinimalController();
        await using var transport = new H4TransportLayer(() => port, port.Dispose, null);
        HciSettings settings = HciSettings.Default with { CommandTimeout = TimeSpan.FromSeconds(2) };
        // No logger: the log of a command encodes it too, and would fail before the transport gets it
        await using var device = new HciDevice(transport, 0xC0FFEEC0FFEE, settings, TimeProvider.System, null);
        // The controller knows no command the setup needs, but once it was reset it answers
        await Should.ThrowAsync<HciCommandFailedException>(() => device.InitializeAsync(Token));

        await Should.ThrowAsync<HciException>(() =>
            device.Host.QueryCommandCompletionAsync<UnencodableCommand, HciLeSetRandomAddressResult>(
                default,
                cancellationToken: Token
            )
        );
        HciLeSetRandomAddressResult next = await device.Host.QueryCommandCompletionAsync<
            HciLeSetRandomAddressCommand,
            HciLeSetRandomAddressResult
        >(new HciLeSetRandomAddressCommand(0xC0FFEEC0FFE1), cancellationToken: Token);

        next.Status.ShouldBe(HciCommandStatus.Success);
    }

    private readonly struct UnencodableCommand : IHciCommand
    {
        public static HciOpCode OpCode => HciOpCode.HCI_LE_Set_Random_Address;

        public int GetByteCount() => 6;

        public bool TryWriteLittleEndian(Span<byte> destination) => false;

        public bool TryWriteLittleEndian(Span<byte> destination, out int bytesWritten)
        {
            bytesWritten = 0;
            return false;
        }

        public bool TryWriteBigEndian(Span<byte> destination) => false;

        public bool TryWriteBigEndian(Span<byte> destination, out int bytesWritten)
        {
            bytesWritten = 0;
            return false;
        }
    }

    /// <summary> The port of a controller that knows two commands and refuses all others </summary>
    private sealed class MinimalController : MemoryStream
    {
        private readonly Channel<byte[]> _answers = Channel.CreateUnbounded<byte[]>();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var opCode = (HciOpCode)BinaryPrimitives.ReadUInt16LittleEndian(buffer.Span[1..]);
            HciCommandStatus status = opCode is HciOpCode.HCI_Reset or HciOpCode.HCI_LE_Set_Random_Address
                ? HciCommandStatus.Success
                : HciCommandStatus.UnknownHciCommand;
            // Command Complete with room for one command
            byte[] answer = [0x04, 0x0E, 0x04, 0x01, buffer.Span[1], buffer.Span[2], (byte)status];
            return _answers.Writer.WriteAsync(answer, cancellationToken);
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            byte[] answer = await _answers.Reader.ReadAsync(cancellationToken);
            answer.CopyTo(buffer);
            return answer.Length;
        }
    }
}
