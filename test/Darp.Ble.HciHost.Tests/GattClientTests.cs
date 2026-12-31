using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Using the services of a foreign peripheral: what is sent to it, and what is made of its answers </summary>
public sealed class GattClientTests
{
    private const GattProperty Everything =
        GattProperty.Read | GattProperty.Write | GattProperty.WriteWithoutResponse | GattProperty.Notify;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryOperation_SendsItsRequest_WithTheHandleThatWasDiscovered()
    {
        // Service 1, declaration 2, value 3, CCCD 4, description 5
        await using Client client = await Client.ConnectAsync(service =>
        {
            service.AddCharacteristic(0x2A19, Everything, [80]);
            service.AddDescriptor(0x2901, "Main"u8.ToArray());
        });
        int before = client.Peripheral.Received.Count;

        RemoteGattCharacteristic level = await client.DiscoverFirstAsync();
        IReadOnlyList<RemoteDescriptor> descriptors = await level.DiscoverDescriptorsAsync(Token);
        using NotificationStream<byte[]> stream = level.Subscribe();
        await level.EnableNotificationsAsync(Token);
        await client.Peripheral.NotifyAsync(0x0003, [79]);
        byte[] value = await level.ReadAsync(Token);
        byte[] description = await descriptors[1].ReadAsync(Token);
        await level.WriteWithoutResponseAsync(new byte[] { 1 }, Token);
        await level.WriteAsync(new byte[] { 2, 3 }, Token);
        await descriptors[1].WriteAsync(new byte[] { 4 }, Token);
        await level.DisableNotificationsAsync(Token);

        level.Uuid.ShouldBe(BleUuid.FromUInt16(0x2A19));
        level.Properties.ShouldBe(Everything);
        descriptors
            .Select(descriptor => descriptor.Uuid)
            .ShouldBe([BleUuid.FromUInt16(0x2902), BleUuid.FromUInt16(0x2901)]);
        (await stream.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([79]);
        value.ShouldBe([80]);
        description.ShouldBe("Main"u8.ToArray());
        client
            .Peripheral.Received.Skip(before)
            .Select(Convert.ToHexString)
            .ShouldBe([
                // Services, then on from the handle after the last one; characteristics; descriptors
                "10" + "0100FFFF" + "0028",
                "10" + "0600FFFF" + "0028",
                "08" + "01000500" + "0328",
                "08" + "03000500" + "0328",
                "04" + "04000500",
                "12" + "0400" + "0100",
                "0A" + "0300",
                "0A" + "0500",
                "52" + "0300" + "01",
                "12" + "0300" + "0203",
                "12" + "0500" + "04",
                "12" + "0400" + "0000",
            ]);
    }

    [Fact]
    public async Task DiscoveryOfManyCharacteristics_TakesSeveralPages()
    {
        await using Client client = await Client.ConnectAsync(
            service =>
            {
                for (ushort uuid = 0xFF01; uuid <= 0xFF05; uuid++)
                    service.AddCharacteristic(uuid, GattProperty.Read);
            },
            mtu: 23
        );

        RemoteGattService service = await client.Connection.DiscoverServiceAsync(0x180F, Token);
        IReadOnlyList<RemoteGattCharacteristic> characteristics = await service.DiscoverCharacteristicsAsync(Token);

        characteristics
            .Select(characteristic => characteristic.Uuid)
            .ShouldBe([.. Enumerable.Range(0xFF01, 5).Select(uuid => BleUuid.FromUInt16((ushort)uuid))]);
        client.Count(AttOpCode.ATT_READ_BY_TYPE_REQ).ShouldBeGreaterThan(1);
    }

    // The service covers the handles 1 to 5
    [Theory]
    // The same page again and again
    [InlineData(AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ, "1106" + "010001000018", true)]
    [InlineData(AttOpCode.ATT_READ_BY_TYPE_REQ, "0907" + "0200" + "120300192A", true)]
    [InlineData(AttOpCode.ATT_FIND_INFORMATION_REQ, "0501" + "04000229", true)]
    // A service that ends before it starts, and half of one
    [InlineData(AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ, "1106" + "050001000018")]
    [InlineData(AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ, "1106" + "010005")]
    // A characteristic without a UUID, and one whose value lies past the end of the service
    [InlineData(AttOpCode.ATT_READ_BY_TYPE_REQ, "0905" + "0200" + "120300")]
    [InlineData(AttOpCode.ATT_READ_BY_TYPE_REQ, "0907" + "0200" + "120900192A")]
    internal async Task AMalformedPage_FailsTheDiscovery_AndTheConnectionStays(
        AttOpCode request,
        string page,
        bool isRepeated = false
    )
    {
        await using Client client = await Client.ConnectAsync(service =>
        {
            service.AddCharacteristic(0x2A19, Everything);
            service.AddDescriptor(0x2901, []);
        });
        var pages = 0;
        client.Peripheral.Script = pdu => pdu[0] == (byte)request && (isRepeated || pages++ is 0) ? page : null;

        BleException exception = await Should.ThrowAsync<BleException>(DiscoverAllAsync().WithWatchdog());
        client.Peripheral.Script = null;
        await DiscoverAllAsync();

        exception.Message.ShouldContain("malformed");

        async Task DiscoverAllAsync() => await (await client.DiscoverFirstAsync()).DiscoverDescriptorsAsync(Token);
    }

    // At the default MTU an answer carries 22 bytes: the value ends in a shorter part, exactly with an answer, or not
    // before the longest an attribute value may be
    [Theory]
    [InlineData(40, 40)]
    [InlineData(22, 22)]
    [InlineData(600, 512)]
    public async Task AValueLongerThanOneAnswer_IsReadWhole(int length, int expected)
    {
        await using Client client = await Client.ConnectAsync(LongValue(length), mtu: 23);
        RemoteGattCharacteristic characteristic = await client.DiscoverFirstAsync();
        RemoteDescriptor descriptor = (await characteristic.DiscoverDescriptorsAsync(Token))[0];

        (await characteristic.ReadAsync(Token)).ShouldBe(Counting(expected));
        (await descriptor.ReadAsync(Token)).ShouldBe(Counting(expected));
    }

    [Theory]
    [InlineData(22, AttErrorCode.AttributeNotLongError)]
    [InlineData(44, AttErrorCode.InvalidOffsetError)]
    // A peer without Read Blob
    [InlineData(22, AttErrorCode.RequestNotSupportedError)]
    internal async Task AValueThatEndsWithAFullAnswer_IsRead_WhenThePeerRefusesToContinue(
        int length,
        AttErrorCode error
    )
    {
        await using Client client = await Client.ConnectAsync(LongValue(length), mtu: 23);
        RemoteGattCharacteristic characteristic = await client.DiscoverFirstAsync();
        client.Peripheral.Script = RefuseToContinue(fromOffset: length, error);

        (await characteristic.ReadAsync(Token)).ShouldBe(Counting(length));
    }

    [Fact]
    public async Task AFailureWhileAValueContinues_FailsTheRead_InsteadOfCuttingTheValue()
    {
        await using Client client = await Client.ConnectAsync(LongValue(60), mtu: 23);
        RemoteGattCharacteristic characteristic = await client.DiscoverFirstAsync();
        client.Peripheral.Script = RefuseToContinue(fromOffset: 44, AttErrorCode.UnlikelyErrorError);

        GattException exception = await Should.ThrowAsync<GattException>(() => characteristic.ReadAsync(Token));

        exception.AttStatus.ShouldBe(GattProtocolStatus.UnlikelyError);
    }

    [Fact]
    public async Task AValue_IsReadWhole_WhenThePeerRaisesTheMtuBeforeItAnswers()
    {
        await using Client client = await Client.ConnectAsync(LongValue(100), mtu: 23);
        RemoteGattCharacteristic characteristic = await client.DiscoverFirstAsync();
        // The answer is sized for the MTU before
        client.Peripheral.HoldAnswers = true;
        Task<byte[]> reading = characteristic.ReadAsync(Token);
        await client.Peripheral.WaitForReceivedAsync(received => received[^1][0] == (byte)AttOpCode.ATT_READ_REQ);

        await client.Controller.PushAsync(
            HciMessages.AttToHost(client.Peripheral.Handle, new AttExchangeMtuReq { ClientRxMtu = 65 })
        );
        client.Peripheral.Mtu = 65;
        client.Peripheral.HoldAnswers = false;
        await client.Peripheral.ReleaseAsync();

        (await reading.WithWatchdog()).ShouldBe(Counting(100));
    }

    /// <summary> The host sends no Read Blob for a caller that gave up, so it has only the start of the value </summary>
    [Fact]
    public async Task ALongReadCancelledBeforeItsFirstAnswer_NeverReturnsPartOfTheValue()
    {
        await using Client client = await Client.ConnectAsync(LongValue(40), mtu: 23);
        RemoteGattCharacteristic characteristic = await client.DiscoverFirstAsync();
        client.Peripheral.HoldAnswers = true;
        using var cancel = new CancellationTokenSource();
        // The answer is there before the thread that sent the request goes on to wait for it
        client.Controller.OnAclSent = () =>
        {
            client.Controller.OnAclSent = null;
            cancel.Cancel();
            Task.Run(AnswerAsync, Token).Wait(TimeSpan.FromSeconds(10), Token).ShouldBeTrue();
        };

        OperationCanceledException error = await Should.ThrowAsync<OperationCanceledException>(() =>
            characteristic.ReadAsync(cancel.Token)
        );

        error.CancellationToken.ShouldBe(cancel.Token);
        client.Peripheral.HoldAnswers = false;
        (await characteristic.ReadAsync(Token).WithWatchdog()).ShouldBe(Counting(40));

        async Task AnswerAsync()
        {
            await client.Peripheral.WaitForReceivedAsync(received => received[^1][0] == (byte)AttOpCode.ATT_READ_REQ);
            await client.Peripheral.ReleaseAsync();
        }
    }

    [Fact]
    public async Task AtTheLargestMtu_AWriteCarriesTheLongestAttributeValue_AndNoMore()
    {
        await using Client client = await Client.ConnectAsync(
            service => service.AddCharacteristic(0xFF01, Everything),
            mtu: 517
        );
        RemoteGattCharacteristic characteristic = await client.DiscoverFirstAsync();

        client.Connection.MaxWritePayloadLength.ShouldBe(512);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => characteristic.WriteAsync(Counting(513), Token));
        await characteristic.WriteAsync(Counting(512), Token);

        client.Peripheral.ValueOf(0x0003).ShouldBe(Counting(512));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurningNotificationsOn_WithoutACccd_IsAFailureOfThePeer(bool hasOtherDescriptor)
    {
        await using Client client = await Client.ConnectAsync(service =>
        {
            service.AddCharacteristic(0x2A19, GattProperty.Read);
            if (hasOtherDescriptor)
                service.AddDescriptor(0x2901, []);
        });
        // Announces notifications without the descriptor that turns them on
        client.Peripheral.SetValue(0x0002, [(byte)GattProperty.Notify, 0x03, 0x00, 0x19, 0x2A]);
        RemoteGattCharacteristic characteristic = await client.DiscoverFirstAsync();

        GattException exception = await Should.ThrowAsync<GattException>(() =>
            characteristic.EnableNotificationsAsync(Token)
        );

        exception.Kind.ShouldBe(GattErrorKind.NotFound);
        client.Connection.Disconnected.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task ACharacteristicWhoseHandleAnotherTookOver_IsNotFound_AndGetsNothingOfTheOther()
    {
        await using Client client = await Client.ConnectAsync(service => service.AddCharacteristic(0x2A19, Everything));
        RemoteGattCharacteristic before = await client.DiscoverFirstAsync();
        using NotificationStream<byte[]> streamBefore = before.Subscribe();
        await before.EnableNotificationsAsync(Token);

        client
            .Peripheral.RemoveServices()
            .AddService(0x180F, service => service.AddCharacteristic(0x2A1A, Everything, [80]));
        RemoteGattCharacteristic after = await client.DiscoverFirstAsync();
        using NotificationStream<byte[]> streamAfter = after.Subscribe();
        await after.EnableNotificationsAsync(Token);
        GattException exception = await Should.ThrowAsync<GattException>(() =>
            before.WriteAsync(new byte[] { 1 }, Token)
        );
        await Should.ThrowAsync<GattException>(() =>
            before.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask()
        );
        await client.Peripheral.NotifyAsync(0x0003, [2]);

        after.Uuid.ShouldBe(BleUuid.FromUInt16(0x2A1A));
        exception.Kind.ShouldBe(GattErrorKind.NotFound);
        client.Peripheral.ValueOf(0x0003).ShouldBe([80]);
        (await streamAfter.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([2]);
        // Ends the streams, so the one before is read to its end
        await client.Connection.DisconnectAsync(Token);
        (await streamBefore.ToArrayAsync(Token).AsTask().WithWatchdog()).ShouldBeEmpty();
    }

    [Fact]
    public async Task EnablingAgainAfterTheCccdMoved_WritesItWhereItIsNow_AndTheStreamGoesOn()
    {
        await using Client client = await Client.ConnectAsync(service => service.AddCharacteristic(0x2A19, Everything));
        RemoteGattCharacteristic before = await client.DiscoverFirstAsync();
        using NotificationStream<byte[]> stream = before.Subscribe();
        await before.EnableNotificationsAsync(Token);

        // A description took the handle of the CCCD, which lies behind it now
        client
            .Peripheral.RemoveServices()
            .AddService(0x180F, service =>
            {
                service.AddCharacteristic(0x2A19, GattProperty.Read);
                service.AddDescriptor(0x2901, []);
                service.AddDescriptor(0x2902, [0x00, 0x00]);
            });
        client.Peripheral.SetValue(0x0002, [(byte)Everything, 0x03, 0x00, 0x19, 0x2A]);
        await (await client.DiscoverFirstAsync()).EnableNotificationsAsync(Token);
        await client.Peripheral.NotifyAsync(0x0003, [1]);

        client
            .Peripheral.Received.Where(pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_REQ)
            .Select(Convert.ToHexString)
            .ShouldBe(["12" + "0400" + "0100", "12" + "0500" + "0100"]);
        (await stream.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([1]);
    }

    /// <summary> A characteristic and its descriptor, both with a value of the length </summary>
    private static Action<FakePeripheral.ServiceBuilder> LongValue(int length) =>
        service =>
        {
            service.AddCharacteristic(0x2A29, GattProperty.Read, Counting(length));
            service.AddDescriptor(0x2901, Counting(length));
        };

    private static byte[] Counting(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)i)];

    /// <summary> Answers each Read Blob from the offset on with the error </summary>
    private static Func<byte[], string?> RefuseToContinue(int fromOffset, AttErrorCode error) =>
        pdu =>
            pdu[0] == (byte)AttOpCode.ATT_READ_BLOB_REQ && BitConverter.ToUInt16(pdu, 3) >= fromOffset
                ? $"010C{Convert.ToHexString(pdu, 1, 2)}{(byte)error:X2}"
                : null;

    /// <summary> An adapter connected to a peripheral that hosts one service </summary>
    private sealed class Client : IAsyncDisposable
    {
        private readonly BleAdapter _adapter;

        private Client(
            FakeController controller,
            FakePeripheral peripheral,
            BleAdapter adapter,
            ConnectedPeripheral connection
        )
        {
            _adapter = adapter;
            Controller = controller;
            Peripheral = peripheral;
            Connection = connection;
        }

        public FakeController Controller { get; }

        public FakePeripheral Peripheral { get; }

        public ConnectedPeripheral Connection { get; }

        public static async Task<Client> ConnectAsync(Action<FakePeripheral.ServiceBuilder> build, ushort mtu = 65)
        {
            var controller = new FakeController();
            FakePeripheral peripheral = new FakePeripheral(controller, 0x0001) { Mtu = mtu }.AddService(0x180F, build);
            BleAdapter adapter = await HciAdapter.OpenAsync(controller);
            ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
            return new Client(controller, peripheral, adapter, connection);
        }

        /// <summary> Discovers the service again and returns its first characteristic </summary>
        public async Task<RemoteGattCharacteristic> DiscoverFirstAsync()
        {
            RemoteGattService service = await Connection.DiscoverServiceAsync(0x180F, Token);
            return (await service.DiscoverCharacteristicsAsync(Token))[0];
        }

        /// <summary> How many requests of the kind the peripheral got </summary>
        public int Count(AttOpCode request) => Peripheral.Received.Count(pdu => pdu[0] == (byte)request);

        public async ValueTask DisposeAsync()
        {
            await _adapter.DisposeAsync();
            await ((IAsyncDisposable)Controller).DisposeAsync();
        }
    }
}
