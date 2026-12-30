using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What a foreign central gets for its ATT requests, byte for byte </summary>
public sealed class AttServerTests
{
    // GAP: service 1, device name 2-3, appearance 4-5. GATT: service 6, Service Changed 7-8 with its CCCD 9,
    // Database Hash 10-11. Then the battery service 12: the level 13-14 with its CCCD 15, a control point 16-17
    private const string Level = "0E00";
    private const string LevelCccd = "0F00";
    private const string Control = "1100";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACentral_DiscoversTheGapAndGattServicesFirst_AndThenTheHostedServices()
    {
        await using Host host = await Host.OpenAsync();

        // Read By Group Type of primary services, then the characteristics and descriptors of the battery service
        string services = await host.RequestAsync("10" + "0100FFFF" + "0028");
        string characteristics = await host.RequestAsync("08" + "0C00FFFF" + "0328");
        string descriptors = await host.RequestAsync("04" + LevelCccd + LevelCccd);

        services.ShouldBe("1106" + "010005000018" + "06000B000118" + "0C0011000F18");
        characteristics.ShouldBe("0907" + "0D00120E00192A" + "10000C110001FF");
        descriptors.ShouldBe("0501" + "0F00" + "0229");
    }

    [Fact]
    public async Task ReadsWritesAndCommands_AreAnsweredWithWhatTheHandlersReturn()
    {
        List<string> written = [];
        await using Host host = await Host.OpenAsync(
            onWrite: (_, value, _) =>
            {
                written.Add(Convert.ToHexString(value.Span));
                return ValueTask.FromResult(
                    value.Span[0] is 0xFF ? GattProtocolStatus.WriteRequestRejected : GattProtocolStatus.Success
                );
            }
        );

        string accepted = await host.RequestAsync("12" + Control + "01");
        string rejected = await host.RequestAsync("12" + Control + "FF");
        // A command gets no answer, so the next one is of the read
        await host.Central.SendAsync(Convert.FromHexString("52" + Control + "07"));
        string read = await host.RequestAsync("0A" + Level);

        accepted.ShouldBe("13");
        rejected.ShouldBe("0112" + Control + "FC");
        read.ShouldBe("0B50");
        written.ShouldBe(["01", "FF", "07"]);
    }

    [Theory]
    // Write: a read-only characteristic, and indications on one that only notifies
    [InlineData("12" + Level + "01", "0112" + Level + "03")]
    [InlineData("12" + LevelCccd + "0200", "0112" + LevelCccd + "FD")]
    // Not supported: Prepare Write and Read Multiple Variable
    [InlineData("16" + Control + "000001", "0116" + "0000" + "06")]
    [InlineData("20" + Level + LevelCccd, "0120" + "0000" + "06")]
    // Discoveries from the invalid handle 0
    [InlineData("10" + "0000FFFF" + "0028", "0110" + "0000" + "01")]
    [InlineData("06" + "0000FFFF" + "0028" + "0F18", "0106" + "0000" + "01")]
    // A length that does not fit the fields of the request, once for each request that is supported
    [InlineData("0205", "0102" + "0000" + "04")]
    [InlineData("040100FFFF00", "0104" + "0000" + "04")]
    [InlineData("060100FFFF00", "0106" + "0000" + "04")]
    [InlineData("080100FFFFFB349B5F8000008000100000032800", "0108" + "0000" + "04")]
    [InlineData("0A", "010A" + "0000" + "04")]
    [InlineData("0C020000", "010C" + "0000" + "04")]
    [InlineData("100100FFFF002800", "0110" + "0000" + "04")]
    [InlineData("1211", "0112" + "0000" + "04")]
    public async Task ARequestThatCannotBeServed_GetsItsError_AndTheLinkServesTheNext(string request, string error)
    {
        await using Host host = await Host.OpenAsync();

        (await host.RequestAsync(request)).ShouldBe(error);

        (await host.RequestAsync("0A" + LevelCccd)).ShouldBe("0B0000");
    }

    [Fact]
    public async Task AValueLongerThanOneAnswer_IsReadInPartsWithReadBlob_OfOneAnswerOfTheApp()
    {
        byte[] value = [.. Enumerable.Range(0, 44).Select(i => (byte)i)];
        var reads = 0;
        await using Host host = await Host.OpenAsync(
            onRead: (_, _) =>
            {
                reads++;
                return ValueTask.FromResult(value);
            }
        );

        // At the default MTU an answer carries 22 bytes; an empty one tells that the value ended with the last
        string first = await host.RequestAsync("0A" + Level);
        string second = await host.RequestAsync("0C" + Level + "1600");
        string end = await host.RequestAsync("0C" + Level + "2C00");
        string beyond = await host.RequestAsync("0C" + Level + "2D00");
        int readsOfTheParts = reads;
        await host.RequestAsync("0A" + Level);

        first.ShouldBe("0B" + Convert.ToHexString(value, 0, 22));
        second.ShouldBe("0D" + Convert.ToHexString(value, 22, 22));
        end.ShouldBe("0D");
        beyond.ShouldBe("010C" + Level + "07");
        // Otherwise the parts could belong to different values
        readsOfTheParts.ShouldBe(1);
        reads.ShouldBe(2);
    }

    [Fact]
    public async Task UuidsOf32Bits_AreSentIn128Bits_AndEveryUuidIsFoundInItsLongForm()
    {
        const string baseUuid = "FB349B5F8000008000100000";
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        var service = new LocalGattServiceBuilder(BleUuid.FromUInt32(0x12345678));
        service.AddCharacteristic(BleUuid.FromUInt32(0x12345679), GattProperty.Read, onRead: (_, _) =>
            ValueTask.FromResult<byte[]>([42])
        );
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        string services = await RequestAsync(central, "10" + "0C00FFFF" + "0028");
        string declarations = await RequestAsync(central, "08" + "0C00FFFF" + baseUuid + "03280000");
        string information = await RequestAsync(central, "04" + "0E000E00");
        string value = await RequestAsync(central, "08" + "0100FFFF" + baseUuid + "79563412");
        string gap = await RequestAsync(central, "06" + "0100FFFF" + "0028" + baseUuid + "00180000");

        services.ShouldBe("1114" + "0C000E00" + baseUuid + "78563412");
        declarations.ShouldBe("0915" + "0D00" + "020E00" + baseUuid + "79563412");
        information.ShouldBe("0502" + "0E00" + baseUuid + "79563412");
        value.ShouldBe("0903" + "0E00" + "2A");
        gap.ShouldBe("07" + "01000500");
    }

    [Fact]
    public async Task OnlyACentralThatTurnedNotificationsOn_GetsThem()
    {
        await using Host host = await Host.OpenAsync();
        var other = new FakeCentral(host.Controller, 0x0002);
        await other.ConnectAsync();

        await host.Level.NotifyAsync(host.Connected, new byte[] { 1 }, Token);
        (await host.RequestAsync("12" + LevelCccd + "0100")).ShouldBe("13");
        await host.Level.NotifyAsync(host.Connected, new byte[] { 2 }, Token);
        await host.Level.NotifyAllAsync(new byte[] { 3 }, Token);
        string cccd = await host.RequestAsync("0A" + LevelCccd);
        (await host.RequestAsync("12" + LevelCccd + "0000")).ShouldBe("13");
        await host.Level.NotifyAsync(host.Connected, new byte[] { 4 }, Token);
        // The answers come after everything sent before
        await host.RequestAsync("0A" + Level);
        string cccdOfTheOther = await RequestAsync(other, "0A" + LevelCccd);

        cccd.ShouldBe("0B0100");
        cccdOfTheOther.ShouldBe("0B0000");
        host.Central.Notifications.Select(sent => (sent.Handle, sent.Value[0])).ShouldBe([(0x0E, 2), (0x0E, 3)]);
        other.Notifications.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACentralThatAsksForALargerMtu_GetsNotificationsUpToTheLongestAttributeValue()
    {
        await using Host host = await Host.OpenAsync();
        await host.RequestAsync("12" + LevelCccd + "0100");
        byte[] longest = [.. Enumerable.Range(0, 512).Select(i => (byte)i)];

        host.Connected.MaxNotificationLength.ShouldBe(20);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            host.Level.NotifyAsync(host.Connected, longest, Token).AsTask()
        );
        // An MTU of 517 has room for 514 bytes, but an attribute value has at most 512
        (await host.RequestAsync("02" + "0502")).ShouldBe("03" + "0502");
        host.Connected.MaxNotificationLength.ShouldBe(512);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            host.Level.NotifyAsync(host.Connected, new byte[513], Token).AsTask()
        );
        await host.Level.NotifyAsync(host.Connected, longest, Token);

        (await host.Central.NextNotificationAsync()).Value.ShouldBe(longest);
    }

    [Fact]
    public async Task NotificationsThatWaitForABuffer_AreDropped_OnceTheCentralTurnsThemOff()
    {
        await using Host host = await Host.OpenAsync();
        await host.RequestAsync("12" + LevelCccd + "0100");
        // The controller has 3 buffers
        host.Controller.CompletePacketsAutomatically = false;
        for (byte i = 1; i <= 3; i++)
            await host.Level.NotifyAsync(host.Connected, new[] { i }, Token);

        // One waits for a buffer, the others for their turn
        Task[] waiting =
        [
            host.Level.NotifyAsync(host.Connected, new byte[] { 10 }, Token).AsTask(),
            host.Level.NotifyAllAsync(new byte[] { 11 }, Token).AsTask(),
            host.Level.NotifyAsync(host.Connected, new byte[] { 12 }, Token).AsTask(),
        ];
        await host.Central.SendAsync(Convert.FromHexString("12" + LevelCccd + "0000"));
        host.Controller.CompletePacketsAutomatically = true;
        await host.Controller.CompletePacketsAsync(host.Central.Handle, 3);
        await Task.WhenAll(waiting).WithWatchdog();
        byte[] off = await host.Central.NextAnswerAsync();
        string on = await host.RequestAsync("12" + LevelCccd + "0100");
        await host.Level.NotifyAsync(host.Connected, new byte[] { 20 }, Token);
        await host.RequestAsync("0A" + LevelCccd);

        off.ShouldBe([0x13]);
        on.ShouldBe("13");
        host.Central.Notifications.Select(sent => (int)sent.Value[0]).ShouldBe([1, 2, 3, 20]);
    }

    [Fact]
    public async Task ARequestWhoseHandlerTakesLongerThanTheAttTimeout_GetsNoAnswer_AndEndsTheConnection()
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Without asynchronous continuations: when SetResult returns, the handler has ended and an answer would be sent
        var release = new TaskCompletionSource<byte[]>();
        Queue<Task<byte[]>> values = new([Task.FromResult<byte[]>([1]), release.Task]);
        await using Host host = await Host.OpenAsync(
            onRead: (_, _) =>
            {
                Task<byte[]> value = values.Dequeue();
                if (!value.IsCompleted)
                    running.SetResult();
                return new ValueTask<byte[]>(value);
            }
        );
        await host.RequestAsync("12" + LevelCccd + "0100");
        Task notifying = Task.CompletedTask;
        var sentAfterTheTimeout = 0;
        host.Controller.Answer(HciOpCode.HCI_Disconnect, _ =>
        {
            // The handler ends late, but before the link does
            int sent = host.Controller.AclPackets.Count;
            release.SetResult([2]);
            notifying = host.Level.NotifyAsync(host.Connected, new byte[] { 3 }, Token).AsTask();
            sentAfterTheTimeout = host.Controller.AclPackets.Count - sent;
            return
            [
                FakeController.CommandStatus(HciOpCode.HCI_Disconnect),
                HciMessages.HciDisconnectionCompleteEvent(
                    host.Central.Handle,
                    HciCommandStatus.ConnectionTerminatedByLocalHost
                ),
            ];
        });

        // The time of the first request does not count for the second
        (await host.RequestAsync("0A" + Level)).ShouldBe("0B01");
        host.Time.Advance(TimeSpan.FromSeconds(20));
        await host.Central.SendAsync(Convert.FromHexString("0A" + Level));
        await running.Task.WithWatchdog();
        host.Time.Advance(TimeSpan.FromSeconds(29));
        host.Controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        host.Time.Advance(TimeSpan.FromSeconds(1));

        (await host.Connected.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.AttTimeout);
        await Should.ThrowAsync<BleDisconnectedException>(notifying.WithWatchdog());
        sentAfterTheTimeout.ShouldBe(0);
    }

    private static async Task<string> RequestAsync(FakeCentral central, string request) =>
        Convert.ToHexString(await central.RequestAsync(Convert.FromHexString(request)));

    /// <summary> An adapter that hosts a battery service, and a central connected to it </summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly BleAdapter _adapter;

        private Host(
            FakeController controller,
            FakeTimeProvider time,
            BleAdapter adapter,
            LocalGattCharacteristic level,
            FakeCentral central
        )
        {
            _adapter = adapter;
            Controller = controller;
            Time = time;
            Level = level;
            Central = central;
            Connected = adapter.Peripheral.ConnectedCentrals.Single();
        }

        public FakeController Controller { get; }

        public FakeTimeProvider Time { get; }

        public LocalGattCharacteristic Level { get; }

        public FakeCentral Central { get; }

        /// <summary> The central as the app sees it </summary>
        public ConnectedCentral Connected { get; }

        public static async Task<Host> OpenAsync(OnReadHandler? onRead = null, OnWriteHandler? onWrite = null)
        {
            var controller = new FakeController();
            var time = new FakeTimeProvider();
            BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
            var service = new LocalGattServiceBuilder(0x180F);
            LocalGattCharacteristic level = service.AddCharacteristic(
                0x2A19,
                GattProperty.Read | GattProperty.Notify,
                onRead: onRead ?? ((_, _) => ValueTask.FromResult<byte[]>([80]))
            );
            service.AddCharacteristic(
                0xFF01,
                GattProperty.Write | GattProperty.WriteWithoutResponse,
                onWrite: onWrite ?? ((_, _, _) => ValueTask.FromResult(GattProtocolStatus.Success))
            );
            await adapter.Peripheral.AddServiceAsync(service, Token);
            var central = new FakeCentral(controller, 0x0001);
            await central.ConnectAsync();
            return new Host(controller, time, adapter, level, central);
        }

        /// <summary> The central sends a request; the PDUs as hex </summary>
        public Task<string> RequestAsync(string request) => AttServerTests.RequestAsync(Central, request);

        public async ValueTask DisposeAsync()
        {
            await _adapter.DisposeAsync();
            await ((IAsyncDisposable)Controller).DisposeAsync();
        }
    }
}
