using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> Discovering, reading and writing what a mock peripheral hosts, and what its handlers get and answer </summary>
public sealed class GattClientTests
{
    private const ushort ValueUuid = 0xFFF1;

    private static readonly TypedCharacteristicDeclaration<ushort, Properties.Read, Properties.Write> Setpoint =
        CharacteristicDeclaration.Create<ushort, Properties.Read, Properties.Write>(ValueUuid);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, new ushort[] { 0x1800, 0x1801, MockHost.ServiceUuid })]
    [InlineData(false, new ushort[] { 0x1800, MockHost.ServiceUuid })]
    public async Task Discovery_FindsThePeripheralsOwnServicesFirst_AndWhatItHosts(
        bool includeGattService,
        ushort[] expected
    )
    {
        await using MockHost mock = await MockHost.OpenAsync(
            service =>
            {
                service.AddCharacteristic(0xFFF1, GattProperty.Notify);
                service.AddCharacteristic(0xFFF2, GattProperty.Write);
            },
            includeGattService: includeGattService
        );
        ConnectedPeripheral connection = await mock.ConnectAsync();

        IReadOnlyList<RemoteGattService> services = await connection.DiscoverServicesAsync(Token);

        services.Select(service => service.Uuid).ShouldBe(expected.Select(BleUuid.FromUInt16));
        (await services[^1].DiscoverCharacteristicsAsync(Token))
            .Select(characteristic => (characteristic.Uuid, characteristic.Properties))
            .ShouldBe([
                (BleUuid.FromUInt16(0xFFF1), GattProperty.Notify),
                (BleUuid.FromUInt16(0xFFF2), GattProperty.Write),
            ]);
    }

    /// <summary> The 128-bit form of a 16-bit UUID, as a UUID string from a data sheet gives it </summary>
    [Fact]
    public async Task Discovery_MatchesAUuidWrittenInAnotherWidth()
    {
        await using MockHost mock = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(ValueUuid, GattProperty.Notify)
        );
        ConnectedPeripheral connection = await mock.ConnectAsync();
        var serviceUuid = BleUuid.FromUInt16(MockHost.ServiceUuid);

        RemoteGattService service = await connection.DiscoverServiceAsync(BleUuid.FromGuid(serviceUuid.Value), Token);
        RemoteCharacteristic<Properties.Notify> characteristic = await service.DiscoverCharacteristicAsync(
            new CharacteristicDeclaration<Properties.Notify>(BleUuid.FromGuid(BleUuid.FromUInt16(ValueUuid).Value)),
            Token
        );

        service.Uuid.ShouldBe(serviceUuid);
        characteristic.Uuid.ShouldBe(BleUuid.FromUInt16(ValueUuid));
    }

    [Fact]
    public async Task DiscoveringWhatThePeripheralDoesNotHave_FailsAsNotFoundOrPropertyMismatch()
    {
        await using MockHost mock = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(ValueUuid, GattProperty.Read)
        );
        ConnectedPeripheral connection = await mock.ConnectAsync();
        RemoteGattService service = await connection.DiscoverServiceAsync(MockHost.ServiceUuid, Token);

        GattException noService = await Should.ThrowAsync<GattException>(() =>
            connection.DiscoverServiceAsync(0x180D, Token)
        );
        GattException noCharacteristic = await Should.ThrowAsync<GattException>(() =>
            service.DiscoverCharacteristicAsync(new CharacteristicDeclaration<Properties.Read>(0xFFF2), Token)
        );
        GattException noWrite = await Should.ThrowAsync<GattException>(() =>
            service.DiscoverCharacteristicAsync(new CharacteristicDeclaration<Properties.Write>(ValueUuid), Token)
        );

        noService.Kind.ShouldBe(GattErrorKind.NotFound);
        noCharacteristic.Kind.ShouldBe(GattErrorKind.NotFound);
        noWrite.Kind.ShouldBe(GattErrorKind.PropertyMismatch);
    }

    [Fact]
    public async Task ATypedCharacteristic_IsEncodedAndDecodedOnBothSides()
    {
        ushort stored = 0;
        ConnectedCentral? writer = null;
        await using MockHost mock = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(
                Setpoint,
                onRead: (_, _) => ValueTask.FromResult(stored),
                onWrite: (central, value, _) =>
                {
                    writer = central;
                    stored = value;
                    return ValueTask.FromResult(GattProtocolStatus.Success);
                }
            )
        );
        RemoteGattService service = await mock.ConnectToServiceAsync();
        TypedRemoteCharacteristic<ushort, Properties.Read, Properties.Write> setpoint =
            await service.DiscoverCharacteristicAsync(Setpoint, Token);

        await setpoint.WriteAsync((ushort)500, Token);

        stored.ShouldBe((ushort)500);
        writer.ShouldBeSameAs(mock.Central);
        (await setpoint.ReadAsync(Token)).ShouldBe((ushort)500);
        (await setpoint.Characteristic.ReadAsync(Token)).ShouldBe([0xF4, 0x01]);
    }

    [Fact]
    public async Task AValueTheDeclarationCannotDecode_FailsTheWriteOfACentral_AndTheReadOfAPeripheral()
    {
        var writes = 0;
        await using MockHost mock = await MockHost.OpenAsync(service =>
        {
            service.AddCharacteristic(Setpoint, onWrite: (_, _, _) =>
            {
                writes++;
                return ValueTask.FromResult(GattProtocolStatus.Success);
            });
            service.AddCharacteristic(0xFFF2, GattProperty.Read, onRead: (_, _) => ValueTask.FromResult<byte[]>([1]));
        });
        RemoteGattService service = await mock.ConnectToServiceAsync();
        RemoteGattCharacteristic setpoint = (await service.DiscoverCharacteristicsAsync(Token))[0];
        TypedRemoteCharacteristic<ushort, Properties.Read> level = await service.DiscoverCharacteristicAsync(
            CharacteristicDeclaration.Create<ushort, Properties.Read>(0xFFF2),
            Token
        );

        GattException write = await Should.ThrowAsync<GattException>(() =>
            setpoint.WriteAsync(new byte[] { 1, 2, 3 }, Token)
        );
        GattException read = await Should.ThrowAsync<GattException>(() => level.ReadAsync(Token));

        write.AttStatus.ShouldBe(GattProtocolStatus.InvalidAttributeValueLength);
        writes.ShouldBe(0);
        read.Kind.ShouldBe(GattErrorKind.InvalidValue);
        // The peripheral answered without an error
        read.AttStatus.ShouldBeNull();
    }

    public static TheoryData<Exception, GattProtocolStatus> HandlerFailures =>
        new()
        {
            {
                new GattException(GattProtocolStatus.InsufficientAuthentication, "Pair first"),
                GattProtocolStatus.InsufficientAuthentication
            },
            { new InvalidOperationException("Handler bug"), GattProtocolStatus.UnlikelyError },
            // The app's own, e.g. an HTTP request that timed out, and not the end of the connection
            { new OperationCanceledException("Timed out"), GattProtocolStatus.UnlikelyError },
        };

    [Theory]
    [MemberData(nameof(HandlerFailures), DisableDiscoveryEnumeration = true)]
    public async Task AHandlerThatThrows_AnswersWithItsAttStatusOrUnlikelyError_AndTheNextRequestRuns(
        Exception failure,
        GattProtocolStatus expected
    )
    {
        var reads = 0;
        await using MockHost mock = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(ValueUuid, GattProperty.Read, onRead: (_, _) =>
                reads++ is 0 ? throw failure : ValueTask.FromResult<byte[]>([1])
            )
        );
        RemoteGattCharacteristic characteristic = await mock.ConnectToCharacteristicAsync();

        GattException exception = await Should.ThrowAsync<GattException>(() => characteristic.ReadAsync(Token));

        exception.AttStatus.ShouldBe(expected);
        (await characteristic.ReadAsync(Token)).ShouldBe([1]);
    }

    [Fact]
    public async Task AnOperationTheCharacteristicDoesNotSupport_FailsWithoutReachingThePeripheral()
    {
        var reads = 0;
        await using MockHost mock = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(ValueUuid, GattProperty.Notify, onRead: (_, _) =>
            {
                reads++;
                return ValueTask.FromResult<byte[]>([]);
            })
        );
        RemoteGattCharacteristic characteristic = await mock.ConnectToCharacteristicAsync();

        GattException exception = await Should.ThrowAsync<GattException>(() => characteristic.ReadAsync(Token));

        exception.Kind.ShouldBe(GattErrorKind.PropertyMismatch);
        reads.ShouldBe(0);
    }

    [Fact]
    public async Task AWriteWithoutResponse_DoesNotWaitForItsHandler_AlsoWhenThatBlocksItsThread()
    {
        using var release = new ManualResetEventSlim();
        var written = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using MockHost mock = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(ValueUuid, GattProperty.WriteWithoutResponse, onWrite: (_, value, _) =>
            {
                release.Wait(Token);
                written.SetResult(value.ToArray());
                return ValueTask.FromResult(GattProtocolStatus.Success);
            })
        );
        RemoteGattCharacteristic characteristic = await mock.ConnectToCharacteristicAsync();

        await characteristic.WriteWithoutResponseAsync(new byte[] { 4 }, Token).AsTask().WithWatchdog();

        written.Task.IsCompleted.ShouldBeFalse();
        release.Set();
        (await written.Task.WithWatchdog()).ShouldBe([4]);
    }

    [Fact]
    public async Task HostedDescriptors_AnswerThroughTheirOwnHandlers_AndAUserDescriptionIsReadOnly()
    {
        byte[] stored = [0];
        await using MockHost mock = await MockHost.OpenAsync(service =>
        {
            LocalGattCharacteristic level = service.AddCharacteristic(ValueUuid, GattProperty.Read);
            level.AddUserDescription("main");
            level.AddDescriptor(
                0xFFFA,
                onRead: (_, _) => ValueTask.FromResult(stored),
                onWrite: (_, value, _) =>
                {
                    stored = value.ToArray();
                    return ValueTask.FromResult(GattProtocolStatus.Success);
                }
            );
        });
        RemoteGattCharacteristic level = await mock.ConnectToCharacteristicAsync();

        IReadOnlyList<RemoteDescriptor> descriptors = await level.DiscoverDescriptorsAsync(Token);
        RemoteDescriptor description = descriptors.Single(d => d.Uuid == BleUuid.FromUInt16(0x2901));
        RemoteDescriptor custom = descriptors.Single(d => d.Uuid == BleUuid.FromUInt16(0xFFFA));
        await custom.WriteAsync(new byte[] { 7 }, Token);

        (await description.ReadAsync(Token)).ShouldBe("main"u8.ToArray());
        (await custom.ReadAsync(Token)).ShouldBe([7]);
        GattException readOnly = await Should.ThrowAsync<GattException>(() =>
            description.WriteAsync(new byte[] { 1 }, Token)
        );
        readOnly.AttStatus.ShouldBe(GattProtocolStatus.WriteNotPermitted);
        int max = mock.Adapter.Central.Connections[0].MaxWritePayloadLength;
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => custom.WriteAsync(new byte[max + 1], Token));
    }

    [Fact]
    public async Task TwoCharacteristicsWithTheSameUuid_EachAnswerThroughTheirOwnHandler()
    {
        await using MockHost mock = await MockHost.OpenAsync(service =>
        {
            service.AddCharacteristic(ValueUuid, GattProperty.Read, onRead: (_, _) =>
                ValueTask.FromResult<byte[]>([1])
            );
            service.AddCharacteristic(ValueUuid, GattProperty.Read, onRead: (_, _) =>
                ValueTask.FromResult<byte[]>([2])
            );
        });

        IReadOnlyList<RemoteGattCharacteristic> characteristics = await MockHost.DiscoverAsync(
            await mock.ConnectAsync()
        );

        (await characteristics[0].ReadAsync(Token)).ShouldBe([1]);
        (await characteristics[1].ReadAsync(Token)).ShouldBe([2]);
    }
}
