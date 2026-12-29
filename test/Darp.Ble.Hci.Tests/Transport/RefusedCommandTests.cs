using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.Hci.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Darp.Ble.Hci.Tests.Transport;

/// <summary> The host on the serial transport </summary>
public sealed class RefusedCommandTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> A defect of this library, which the transport finds: it takes no packet it cannot write </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACommandThatCannotBeEncoded_EndsTheSession(bool hasLogger)
    {
        await using var transport = new H4TransportLayer(new MinimalController(), null);
        await using HciDevice device = await OpenAsync(transport, hasLogger ? NullLoggerFactory.Instance : null);

        HciException failure = await Should.ThrowAsync<HciException>(() =>
            device
                .Host.QueryCommandCompletionAsync<UnencodableCommand, HciStatusResult>(default, Token)
                .WaitAsync(TimeSpan.FromSeconds(10), Token)
        );

        failure.InnerException.ShouldBeOfType<HciException>().Message.ShouldContain("could not be encoded");
        (await device.Host.Over.WaitAsync(TimeSpan.FromSeconds(10), Token)).ShouldBeSameAs(failure.InnerException);
    }

    /// <summary> The log of a command encodes it too, which is only for those who read it </summary>
    [Fact]
    public async Task ACommandNobodyLogs_IsEncodedOnce()
    {
        await using var transport = new H4TransportLayer(new MinimalController(), null);
        await using HciDevice device = await OpenAsync(transport, NullLoggerFactory.Instance);
        var writes = new StrongBox<int>();

        (CommandOutcome outcome, _) = await device
            .Host.RunCommandAsync<CountingCommand, HciStatusResult>(new CountingCommand(writes), Token)
            .WaitAsync(TimeSpan.FromSeconds(10), Token);

        outcome.Result.ShouldBe(CommandResult.Refused);
        writes.Value.ShouldBe(1);
    }

    private static async Task<HciDevice> OpenAsync(H4TransportLayer transport, ILoggerFactory? loggerFactory)
    {
        HciSettings settings = HciSettings.Default with { CommandTimeout = TimeSpan.FromSeconds(2) };
        var device = new HciDevice(transport, 0xC0FFEEC0FFEE, settings, TimeProvider.System, loggerFactory);
        // The controller knows no command the setup needs, but once it was reset it answers
        await Should.ThrowAsync<HciCommandFailedException>(() => device.InitializeAsync(Token));
        return device;
    }

    private readonly struct CountingCommand(StrongBox<int> writes) : IHciCommand
    {
        private readonly StrongBox<int> _writes = writes;

        public static HciOpCode OpCode => HciOpCode.HCI_LE_Set_Random_Address;

        public int GetByteCount() => 6;

        public bool TryWriteLittleEndian(Span<byte> destination)
        {
            _writes.Value++;
            return true;
        }

        public bool TryWriteLittleEndian(Span<byte> destination, out int bytesWritten)
        {
            bytesWritten = GetByteCount();
            return TryWriteLittleEndian(destination);
        }

        public bool TryWriteBigEndian(Span<byte> destination) => false;

        public bool TryWriteBigEndian(Span<byte> destination, out int bytesWritten)
        {
            bytesWritten = 0;
            return false;
        }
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

    /// <summary> The port of a controller that knows the reset and refuses all others </summary>
    private sealed class MinimalController : MemoryStream
    {
        private readonly Channel<byte[]> _answers = Channel.CreateUnbounded<byte[]>();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var opCode = (HciOpCode)BinaryPrimitives.ReadUInt16LittleEndian(buffer.Span[1..]);
            HciCommandStatus status =
                opCode is HciOpCode.HCI_Reset ? HciCommandStatus.Success : HciCommandStatus.UnknownHciCommand;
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
