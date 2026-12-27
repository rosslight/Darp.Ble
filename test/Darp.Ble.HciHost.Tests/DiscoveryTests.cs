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

    // Its characteristic: declared at 0x0002, read and notify, value at 0x0003, UUID 0x2A19
    private const string Characteristic = "0907" + "0200" + "120300192A";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    // The first service again on every page
    [InlineData("1106" + "010001000018")]
    // A service that ends before it starts
    [InlineData("1106" + "050001000018")]
    // The second service of the page starts within the first
    [InlineData("1106" + "010005000018" + "050009000118")]
    public async Task DiscoveringServices_Fails_WhenTheAnswerDoesNotMoveForward(string page)
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Scripted(controller, Repeat(ReadByGroupType, page));
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);

        (
            await Should.ThrowAsync<BleException>(connection.DiscoverServicesAsync(Token).WithWatchdog())
        ).Message.ShouldContain("malformed");
    }

    [Fact]
    public async Task DiscoveringCharacteristics_Fails_WhenTheAnswerDoesNotMoveForward()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Scripted(controller, Repeat(ReadByType, Characteristic));
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);

        (
            await Should.ThrowAsync<BleException>(service.DiscoverCharacteristicsAsync(Token).WithWatchdog())
        ).Message.ShouldContain("malformed");
    }

    [Fact]
    public async Task DiscoveringDescriptors_Fails_WhenTheAnswerDoesNotMoveForward()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Scripted(
            controller,
            Page(ReadByType, () => Characteristic),
            Repeat(FindInformation, "0501" + "04000229")
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic characteristic = await DiscoverCharacteristicAsync(connection);

        (
            await Should.ThrowAsync<BleException>(characteristic.DiscoverDescriptorsAsync(Token).WithWatchdog())
        ).Message.ShouldContain("malformed");
    }

    [Fact]
    public async Task AttributesPastTheRangeAskedFor_AreNotPartOfTheDiscovery()
    {
        await using var controller = new FakeController();
        // The first characteristic ends at 0x0005, but the peer lists the attributes of the second one as well
        FakePeripheral peripheral = Scripted(
            controller,
            Page(ReadByType, () => Characteristic + "0600" + "0207001A2A"),
            Page(FindInformation, () => "0501" + "04000229" + "06000328" + "07001A2A")
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic characteristic = await DiscoverCharacteristicAsync(connection);

        IReadOnlyList<RemoteDescriptor> descriptors = await characteristic.DiscoverDescriptorsAsync(Token);

        descriptors.ShouldHaveSingleItem().Uuid.ShouldBe(BleUuid.FromUInt16(0x2902));
    }

    [Fact]
    public async Task ACancelledDiscovery_AsksForNoFurtherPage()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Scripted(controller, Page(ReadByGroupType, () => "1106" + "010005000F18"));
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        peripheral.HoldAnswers = true;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task discovering = connection.DiscoverServicesAsync(cancel.Token);
        await peripheral.WaitForReceivedAsync(received => received.Any(pdu => pdu[0] == ReadByGroupType));

        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(discovering);
        peripheral.HoldAnswers = false;
        await peripheral.ReleaseAsync();
        // The next discovery goes out once the cancelled one ended
        await connection.DiscoverServicesAsync(Token);

        peripheral
            .Received.Where(pdu => pdu[0] == ReadByGroupType)
            .Select(pdu => ReadHandle(pdu.AsSpan(1)))
            .ShouldBe([0x0001, 0x0001, 0x0006]);
    }

    [Theory]
    // Properties and half a value handle
    [InlineData("0904" + "0200" + "1203")]
    // No UUID
    [InlineData("0905" + "0200" + "120300")]
    // A UUID of three bytes
    [InlineData("0908" + "0200" + "120300192A00")]
    public async Task ACharacteristicDeclarationThatCannotBeRead_FailsWithABleException(string page)
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Scripted(controller, Page(ReadByType, () => page));
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);

        (
            await Should.ThrowAsync<BleException>(service.DiscoverCharacteristicsAsync(Token).WithWatchdog())
        ).Message.ShouldContain("malformed");
    }

    [Theory]
    // No handle
    [InlineData("0000")]
    // The declaration itself
    [InlineData("0200")]
    // The value of the next characteristic
    [InlineData("0600")]
    // Past the end of the service, for the last characteristic
    [InlineData("0300", "0900")]
    public async Task ACharacteristicWhoseValueLiesOutsideOfIt_FailsWithABleException(
        string valueHandle,
        string nextValueHandle = "0600"
    )
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Scripted(
            controller,
            Page(ReadByGroupType, () => "1106" + "010007000F18"),
            Page(ReadByType, () => "0907" + "0200" + $"10{valueHandle}192A" + "0500" + $"10{nextValueHandle}1A2A")
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);

        (
            await Should.ThrowAsync<BleException>(service.DiscoverCharacteristicsAsync(Token).WithWatchdog())
        ).Message.ShouldContain("malformed");
    }

    [Fact]
    public async Task AFailedDiscovery_LeavesTheKnownCharacteristicsAsTheyAre()
    {
        await using var controller = new FakeController();
        string first = Characteristic;
        FakePeripheral peripheral = Scripted(
            controller,
            Page(ReadByType, () => first),
            Page(FindInformation, () => "0501" + "04000229"),
            pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_REQ ? "13" : null
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic characteristic = await DiscoverCharacteristicAsync(connection);
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        await characteristic.EnableNotificationsAsync(Token);
        Func<byte[], string?>? wellFormed = peripheral.Script;

        // Another characteristic took the handle, but the declaration on the next page is too short
        first = "0907" + "0200" + "1003001A2A";
        peripheral.Script = pdu =>
            wellFormed?.Invoke(pdu) is { } answer
            && !(pdu[0] == ReadByType && answer.StartsWith("01", StringComparison.Ordinal))
                ? answer
                : "0904" + "0600" + "0207";
        await Should.ThrowAsync<BleException>(DiscoverCharacteristicAsync(connection));
        await peripheral.NotifyAsync(0x0003, [1]);

        (await stream.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([1]);
    }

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

    [Fact]
    public async Task DiscoveringServicesAgain_FindsTheServiceThatTookTheHandles()
    {
        await using var controller = new FakeController();
        string services = Service;
        FakePeripheral peripheral = Scripted(controller, Page(ReadByGroupType, () => services));
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        await connection.DiscoverServicesAsync(Token);

        services = "1106" + "0100FFFF0A18";

        (await connection.DiscoverServicesAsync(Token))
            .ShouldHaveSingleItem()
            .Uuid.ShouldBe(BleUuid.FromUInt16(0x180A));
    }

    [Fact]
    public async Task DiscoveringCharacteristicsAgain_FindsTheOneThatTookTheHandle_WhoseNotificationsAreItsOwn()
    {
        await using var controller = new FakeController();
        string characteristics = Characteristic;
        FakePeripheral peripheral = Scripted(
            controller,
            Page(ReadByType, () => characteristics),
            Page(FindInformation, () => "0501" + "04000229"),
            pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_REQ ? "13" : null
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic before = await DiscoverCharacteristicAsync(connection);
        using NotificationStream<byte[]> streamBefore = before.Subscribe();
        await before.EnableNotificationsAsync(Token);

        characteristics = "0907" + "0200" + "1003001A2A";
        RemoteGattCharacteristic after = await DiscoverCharacteristicAsync(connection);
        using NotificationStream<byte[]> streamAfter = after.Subscribe();
        await after.EnableNotificationsAsync(Token);
        await peripheral.NotifyAsync(0x0003, [1]);

        after.Uuid.ShouldBe(BleUuid.FromUInt16(0x2A1A));
        after.Properties.ShouldBe(GattProperty.Notify);
        (await streamAfter.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([1]);
        await connection.DisconnectAsync(Token);
        (await streamBefore.ToArrayAsync(Token).AsTask().WithWatchdog()).ShouldBeEmpty();
    }

    [Fact]
    public async Task DiscoveringAgain_KeepsTheStreamsOfACharacteristicThatIsStillThere()
    {
        await using var controller = new FakeController();
        string characteristics = Characteristic;
        FakePeripheral peripheral = Scripted(
            controller,
            Page(ReadByType, () => characteristics),
            Page(FindInformation, () => "0501" + "04000229"),
            pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_REQ ? "13" : null
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic characteristic = await DiscoverCharacteristicAsync(connection);
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        await characteristic.EnableNotificationsAsync(Token);

        // It can be written now too, and another characteristic follows it, so its descriptors end earlier
        characteristics = "0907" + "0200" + "1A0300192A" + "0600" + "0207001A2A";
        RemoteGattCharacteristic again = await DiscoverCharacteristicAsync(connection);
        await again.DiscoverDescriptorsAsync(Token);
        await peripheral.NotifyAsync(0x0003, [1]);

        (await stream.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([1]);
        again.Properties.ShouldBe(GattProperty.Read | GattProperty.Write | GattProperty.Notify);
        Convert.ToHexString(peripheral.Received[^1]).ShouldBe("04" + "0500" + "0500");
    }

    [Fact]
    public async Task DiscoveringDescriptorsAgain_FindsWhatTheCharacteristicHasNow()
    {
        await using var controller = new FakeController();
        string descriptors = "0501" + "04000229";
        FakePeripheral peripheral = Scripted(
            controller,
            Page(ReadByType, () => Characteristic),
            Page(FindInformation, () => descriptors)
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic characteristic = await DiscoverCharacteristicAsync(connection);
        await characteristic.DiscoverDescriptorsAsync(Token);

        descriptors = "0501" + "04000129" + "05000229";

        (await characteristic.DiscoverDescriptorsAsync(Token))
            .Select(descriptor => descriptor.Uuid)
            .ShouldBe([BleUuid.FromUInt16(0x2901), BleUuid.FromUInt16(0x2902)]);
    }

    [Fact]
    public async Task EnablingNotificationsAfterDiscoveringAgain_WritesTheCccdWhereItIsNow()
    {
        await using var controller = new FakeController();
        string descriptors = "0501" + "04000229";
        FakePeripheral peripheral = Scripted(
            controller,
            Page(ReadByType, () => Characteristic),
            Page(FindInformation, () => descriptors),
            pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_REQ ? "13" : null
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        await (await DiscoverCharacteristicAsync(connection)).DiscoverDescriptorsAsync(Token);

        descriptors = "0501" + "04000129" + "05000229";
        await (await DiscoverCharacteristicAsync(connection)).EnableNotificationsAsync(Token);

        Convert.ToHexString(peripheral.Received[^1]).ShouldBe("12" + "0500" + "0100");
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

    /// <summary> Always the same page; given up after 100 requests, so a discovery that asks forever does not hang the test </summary>
    private static Func<byte[], string?> Repeat(byte opCode, string page)
    {
        var requests = 0;
        return pdu =>
            pdu[0] != opCode ? null
            : requests++ < 100 ? page
            : NotFound(opCode);
    }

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
