using Darp.Ble.Data;
using Darp.Ble.Data.AssignedNumbers;
using Darp.Ble.Gatt;
using Darp.Ble.Gatt.Services;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Scenarios;

/// <summary> What a central does with the services of a host, the same on every backend </summary>
public abstract class GattScenarios(Backend backend)
{
    private const GattProperty Everything =
        GattProperty.Read | GattProperty.Write | GattProperty.WriteWithoutResponse | GattProperty.Notify;

    private readonly Backend _backend = backend;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Discovery_FindsTheGapAndGattServices_AndWhatTheHostAdded()
    {
        await using ScenarioLink link = await ConnectAsync(service =>
        {
            service.AddCharacteristic(0x2A19, GattProperty.Read | GattProperty.Notify, onRead: Answer([80]));
            service.AddCharacteristic(0xFF01, GattProperty.Write);
        });

        IReadOnlyList<RemoteGattService> services = await link.Connection.DiscoverServicesAsync(Token);
        IReadOnlyList<RemoteGattCharacteristic> characteristics = await services[2].DiscoverCharacteristicsAsync(Token);
        GattException missing = await Should.ThrowAsync<GattException>(() =>
            link.Connection.DiscoverServiceAsync(0x180D, Token)
        );

        services.Select(service => service.Uuid).ShouldBe([Uuid(0x1800), Uuid(0x1801), Uuid(0x180F)]);
        characteristics
            .Select(characteristic => (characteristic.Uuid, characteristic.Properties))
            .ShouldBe([(Uuid(0x2A19), GattProperty.Read | GattProperty.Notify), (Uuid(0xFF01), GattProperty.Write)]);
        missing.Kind.ShouldBe(GattErrorKind.NotFound);
    }

    [Fact]
    public async Task TheGapService_ShowsTheNameAndAppearanceTheHostHasNow()
    {
        await using ScenarioLink link = await ConnectAsync(_ => { });
        RemoteGapService gap = await link.Connection.DiscoverGapServiceAsync(Token);

        (await gap.DeviceName.ReadAsync(Token)).ShouldBe(link.Host.Name);
        (await gap.Appearance.ReadAsync(Token)).ShouldBe(AppearanceValues.Unknown);
        link.Host.Peripheral.DeviceName = "Sensor";
        link.Host.Peripheral.Appearance = AppearanceValues.Computer;

        (await gap.DeviceName.ReadAsync(Token)).ShouldBe("Sensor");
        (await gap.Appearance.ReadAsync(Token)).ShouldBe(AppearanceValues.Computer);
    }

    [Fact]
    public async Task ReadsAndWrites_ReachTheHandlersInCallOrder_WithTheCentralTheyComeFrom()
    {
        List<string> handled = [];
        List<BleAddress> centrals = [];
        await using ScenarioLink link = await ConnectAsync(service =>
            service.AddCharacteristic(
                0xFF01,
                Everything,
                onRead: (central, _) =>
                {
                    handled.Add("read");
                    centrals.Add(central.Address);
                    return ValueTask.FromResult<byte[]>([(byte)handled.Count]);
                },
                onWrite: (central, value, _) =>
                {
                    handled.Add($"write {Convert.ToHexString(value.Span)}");
                    centrals.Add(central.Address);
                    return ValueTask.FromResult(GattProtocolStatus.Success);
                }
            )
        );
        RemoteGattCharacteristic characteristic = (await link.DiscoverAsync())[0];

        Task<byte[]> first = characteristic.ReadAsync(Token);
        Task write = characteristic.WriteAsync(new byte[] { 0x0A, 0x0B }, Token);
        // A write without response has no order with the requests unless the app awaits them
        await Task.WhenAll(first, write).WithWatchdog();
        await characteristic.WriteWithoutResponseAsync(new byte[] { 0x0C }, Token);
        byte[] last = await characteristic.ReadAsync(Token).WithWatchdog();

        handled.ShouldBe(["read", "write 0A0B", "write 0C", "read"]);
        centrals.Distinct().ShouldBe([link.Central.RandomAddress]);
        (await first).ShouldBe([1]);
        last.ShouldBe([4]);
    }

    [Fact]
    public async Task AHandlersFailure_IsTheCentralsAnswer_AndTheNextRequestWorks()
    {
        Queue<Func<byte[]>> reads = new([
            () => throw new GattException(GattProtocolStatus.InsufficientAuthentication, "Pair first"),
            () => throw new InvalidOperationException("Handler bug"),
            () => [1],
        ]);
        await using ScenarioLink link = await ConnectAsync(service =>
            service.AddCharacteristic(
                0xFF01,
                Everything,
                onRead: (_, _) => ValueTask.FromResult(reads.Dequeue()()),
                onWrite: (_, value, _) =>
                    ValueTask.FromResult(
                        value.Span[0] is 0xFF ? GattProtocolStatus.WriteRequestRejected : GattProtocolStatus.Success
                    )
            )
        );
        RemoteGattCharacteristic characteristic = (await link.DiscoverAsync())[0];

        (await StatusOfAsync(characteristic.ReadAsync(Token))).ShouldBe(GattProtocolStatus.InsufficientAuthentication);
        (await StatusOfAsync(characteristic.ReadAsync(Token))).ShouldBe(GattProtocolStatus.UnlikelyError);
        (await characteristic.ReadAsync(Token)).ShouldBe([1]);
        (await StatusOfAsync(characteristic.WriteAsync(new byte[] { 0xFF }, Token))).ShouldBe(
            GattProtocolStatus.WriteRequestRejected
        );
        await characteristic.WriteAsync(new byte[] { 0x01 }, Token);
    }

    [Fact]
    public async Task AWriteLongerThanTheMaxWritePayload_IsRejected_WithoutReachingTheHost()
    {
        List<int> written = [];
        await using ScenarioLink link = await ConnectAsync(service =>
            service.AddCharacteristic(0xFF01, Everything, onRead: Answer([]), onWrite: (_, value, _) =>
            {
                written.Add(value.Length);
                return ValueTask.FromResult(GattProtocolStatus.Success);
            })
        );
        RemoteGattCharacteristic characteristic = (await link.DiscoverAsync())[0];
        int max = link.Connection.MaxWritePayloadLength;

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => characteristic.WriteAsync(new byte[max + 1], Token));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            characteristic.WriteWithoutResponseAsync(new byte[max + 1], Token).AsTask()
        );
        await characteristic.WriteWithoutResponseAsync(new byte[max - 1], Token);
        await characteristic.WriteAsync(new byte[max], Token);

        written.ShouldBe([max - 1, max]);
    }

    // Whole although a packet, or an answer, carries less; but an attribute value has at most 512 bytes
    [Theory]
    [InlineData(300, 300)]
    [InlineData(600, 512)]
    public async Task ALongValue_IsReadWhole_UpToTheLongestAttributeValue(int length, int expected)
    {
        byte[] value = Counting(length);
        await using ScenarioLink link = await ConnectAsync(service =>
            service.AddCharacteristic(0xFF01, GattProperty.Read, onRead: Answer(value))
        );

        byte[] read = await (await link.DiscoverAsync())[0].ReadAsync(Token);

        read.ShouldBe(value[..expected]);
    }

    [Fact]
    public async Task Descriptors_AnswerThroughTheirOwnHandlers_AndAUserDescriptionIsReadOnly()
    {
        byte[] stored = [0];
        await using ScenarioLink link = await ConnectAsync(service =>
        {
            LocalGattCharacteristic hosted = service.AddCharacteristic(0xFF01, GattProperty.Read, onRead: Answer([]));
            hosted.AddUserDescription("main");
            hosted.AddDescriptor(
                0xFFFA,
                onRead: (_, _) => ValueTask.FromResult(stored),
                onWrite: (_, value, _) =>
                {
                    stored = value.ToArray();
                    return ValueTask.FromResult(GattProtocolStatus.Success);
                }
            );
        });

        IReadOnlyList<RemoteDescriptor> descriptors = await (await link.DiscoverAsync())[0]
            .DiscoverDescriptorsAsync(Token);
        await descriptors[1].WriteAsync(new byte[] { 7 }, Token);

        descriptors.Select(descriptor => descriptor.Uuid).ShouldBe([Uuid(0x2901), Uuid(0xFFFA)]);
        (await descriptors[0].ReadAsync(Token)).ShouldBe("main"u8.ToArray());
        (await descriptors[1].ReadAsync(Token)).ShouldBe([7]);
        (await StatusOfAsync(descriptors[0].WriteAsync(new byte[] { 1 }, Token))).ShouldBe(
            GattProtocolStatus.WriteNotPermitted
        );
        int max = link.Connection.MaxWritePayloadLength;
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => descriptors[1].WriteAsync(new byte[max + 1], Token));
    }

    [Fact]
    public async Task Notifications_ReachTheStreamOnceTheyAreOn_UpToTheLongestTheCentralTakes()
    {
        LocalGattCharacteristic? added = null;
        await using ScenarioLink link = await ConnectAsync(service =>
            added = service.AddCharacteristic(0xFF01, GattProperty.Notify)
        );
        LocalGattCharacteristic hosted = added.ShouldNotBeNull();
        RemoteGattCharacteristic characteristic = (await link.DiscoverAsync())[0];
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        byte[] longest = Counting(link.ConnectedCentral.MaxNotificationLength);

        await hosted.NotifyAsync(link.ConnectedCentral, new byte[] { 1 }, Token);
        await characteristic.EnableNotificationsAsync(Token);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            hosted.NotifyAsync(link.ConnectedCentral, new byte[longest.Length + 1], Token).AsTask()
        );
        await hosted.NotifyAsync(link.ConnectedCentral, longest, Token);

        (await stream.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe(longest);
    }

    [Fact]
    public async Task ACharacteristicDiscoveredAgain_IsTheSame_SoItsStreamsGoOn()
    {
        LocalGattCharacteristic? added = null;
        await using ScenarioLink link = await ConnectAsync(service =>
            added = service.AddCharacteristic(0xFF01, GattProperty.Notify)
        );
        LocalGattCharacteristic hosted = added.ShouldNotBeNull();
        using NotificationStream<byte[]> stream = (await link.DiscoverAsync())[0].Subscribe();

        await (await link.DiscoverAsync())[0].EnableNotificationsAsync(Token);
        await hosted.NotifyAsync(link.ConnectedCentral, new byte[] { 7 }, Token);

        (await stream.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([7]);
    }

    private Task<ScenarioLink> ConnectAsync(Action<LocalGattServiceBuilder> build) =>
        ScenarioLink.ConnectAsync(_backend, build);

    private static OnReadHandler Answer(byte[] value) => (_, _) => ValueTask.FromResult(value);

    private static BleUuid Uuid(ushort value) => BleUuid.FromUInt16(value);

    private static byte[] Counting(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)i)];

    private static async Task<GattProtocolStatus?> StatusOfAsync(Task refused) =>
        (await Should.ThrowAsync<GattException>(refused.WithWatchdog())).AttStatus;
}

public sealed class MockGattScenarios() : GattScenarios(Backend.Mock);

public sealed class HciHostGattScenarios() : GattScenarios(Backend.HciHost);
