using System.Buffers.Binary;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Discovering a peripheral whose answers are wrong, or whose services change while it is connected </summary>
public sealed class DiscoveryTests
{
    private const byte ReadByGroupType = (byte)AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ;
    private const byte ReadByType = (byte)AttOpCode.ATT_READ_BY_TYPE_REQ;
    private const byte FindInformation = (byte)AttOpCode.ATT_FIND_INFORMATION_REQ;

    // One service over all handles: UUID 0x180F
    private const string Service = "1106" + "0100FFFF0F18";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    // No length
    [InlineData("11")]
    // Half an entry
    [InlineData("1106" + "010005")]
    // An error response without its handle and error
    [InlineData("0110")]
    public async Task AnAnswerThatCannotBeRead_FailsItsRequestAtOnce_AndTheConnectionStays(string answer)
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Scripted(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        Func<byte[], string?>? wellFormed = peripheral.Script;
        peripheral.Script = _ => answer;

        (
            await Should.ThrowAsync<BleException>(connection.DiscoverServicesAsync(Token).WithWatchdog())
        ).Message.ShouldContain("malformed");
        peripheral.Script = wellFormed;

        (await connection.DiscoverServicesAsync(Token))
            .ShouldHaveSingleItem()
            .Uuid.ShouldBe(BleUuid.FromUInt16(0x180F));
    }

    [Fact]
    public async Task AnMtuAnswerThatCannotBeRead_FailsConnecting()
    {
        await using var controller = new FakeController();
        var peripheral = new FakePeripheral(controller, 0x0001) { Script = _ => "0317" };
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        Task<ConnectedPeripheral> connecting = HciAdapter.ConnectAsync(adapter, controller, peripheral);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
        await peripheral.DisconnectAsync(HciCommandStatus.ConnectionTerminatedByLocalHost);

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(connecting.WithWatchdog());
        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
        exception.Message.ShouldContain("malformed");
    }

    /// <summary> A peripheral that answers from the first of the scripts with an answer, else with the one service and nothing in it </summary>
    private static FakePeripheral Scripted(FakeController controller, params Func<byte[], string?>[] scripts) =>
        new(controller, 0x0001)
        {
            Script = pdu =>
                scripts
                    .Append(Page(ReadByGroupType, () => Service))
                    .Select(script => script(pdu))
                    .FirstOrDefault(answer => answer is not null)
                ?? (pdu[0] is ReadByGroupType or ReadByType or FindInformation ? NotFound(pdu[0]) : null),
        };

    /// <summary> One page, for requests that start at its first handle or before </summary>
    private static Func<byte[], string?> Page(byte opCode, Func<string> page) =>
        pdu =>
            pdu[0] == opCode && ReadHandle(pdu.AsSpan(1)) <= ReadHandle(Convert.FromHexString(page()).AsSpan(2))
                ? page()
                : null;

    private static ushort ReadHandle(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);

    private static string NotFound(byte requestOpCode) => $"01{requestOpCode:X2}00000A";

    private static async Task<RemoteGattCharacteristic> DiscoverCharacteristicAsync(ConnectedPeripheral connection) =>
        (await (await connection.DiscoverServiceAsync(0x180F, Token)).DiscoverCharacteristicsAsync(Token))[0];
}
