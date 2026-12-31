using Darp.Ble.Connections;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A link ends once, and only when it is down </summary>
public sealed class LinkEndTests
{
    private const HciOpCode Disconnect = HciOpCode.HCI_Disconnect;
    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> Otherwise it would stay up, and its peer could not be connected again </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ALinkNobodyTakes_IsTakenDown(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, _time, loggerFactory: null);
        await device.InitializeAsync(Token);

        await controller.PushAsync(HciAdapter.ConnectionComplete(1, role: role));

        HciMessage disconnect = await controller.WaitForCommandAsync(Disconnect).WithWatchdog();
        // Behind the opcode (2) and the length (1)
        BitConverter.ToUInt16(disconnect.PduBytes, 3).ShouldBe((ushort)1);
    }

    [Theory]
    [InlineData(HciCommandStatus.Success)]
    [InlineData(HciCommandStatus.CommandDisallowed)]
    internal async Task ADisconnectWithoutAnEnd_LosesTheAdapter(HciCommandStatus answer)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);
        await new FakeCentral(controller, 1).ConnectAsync();
        await new FakeCentral(controller, 2).ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.First();
        ConnectedCentral other = adapter.Peripheral.ConnectedCentrals.Last();
        controller.Answer(Disconnect, _ => [FakeController.CommandStatus(Disconnect, answer)]);

        Task disconnecting = central.DisconnectAsync(Token);
        await HciAdapter.TimeOutAsync(disconnecting, _time);

        await disconnecting.WithWatchdog();
        BleException? loss = await adapter.Closed.WithWatchdog();
        loss.ShouldNotBeNull().Message.ShouldContain("0x001");
        loss.Message.Contains(nameof(HciCommandStatus.CommandDisallowed), StringComparison.Ordinal)
            .ShouldBe(answer is HciCommandStatus.CommandDisallowed);
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        (await other.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.TransportLost);
    }
}
