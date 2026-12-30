using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A controller that reports a hardware error lost everything it did and answers nothing until it is reset, which opening it again does </summary>
public sealed class HardwareErrorTests
{
    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static readonly HciMessage HardwareError = HciMessage.EventToHost(HciEventCode.HCI_Hardware_Error, [0x01]);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheConnectionToAPeripheral_Ends()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller);

        await controller.PushAsync(HardwareError);

        DisconnectInfo end = await connection.Disconnected.WaitAsync(Watchdog, Token);
        end.Reason.ShouldBe(DisconnectReason.TransportLost);
    }

    [Fact]
    public async Task TheConnectionOfACentral_Ends()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using IAsyncEnumerator<ConnectedCentral> centrals = adapter
            .Peripheral.WatchCentralsAsync(Token)
            .GetAsyncEnumerator(Token);
        ValueTask<bool> connected = centrals.MoveNextAsync();
        await new FakeCentral(controller, 0x0001).ConnectAsync();
        (await connected).ShouldBeTrue();

        await controller.PushAsync(HardwareError);

        DisconnectInfo end = await centrals.Current.Disconnected.WaitAsync(Watchdog, Token);
        end.Reason.ShouldBe(DisconnectReason.TransportLost);
    }

    [Fact]
    public async Task WhatIsUnderWay_FailsAtOnce_AndSoDoesWhatFollows()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Task connecting = ConnectAsync(adapter);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await controller.PushAsync(HardwareError);

        await ShouldBeUnreachableAsync(connecting);
        controller.StartRecording();
        await ShouldBeUnreachableAsync(ConnectAsync(adapter));
        await Should.ThrowAsync<BleException>(ScanAsync(adapter).WaitAsync(Watchdog, Token));
        controller.Commands.ShouldBeEmpty();
        await adapter.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);
    }

    [Fact]
    public async Task ARunningScan_EndsWithAnError()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Task scan = ScanAsync(adapter);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);

        await controller.PushAsync(HardwareError);

        await Should.ThrowAsync<BleException>(scan.WaitAsync(Watchdog, Token));
    }

    [Fact]
    public async Task AnAppThatClosesTheAdapterBlocking_WhenItsCommandFails_DoesNotHang()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Hold(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        Task closing = ConnectThenCloseAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await controller.PushAsync(HardwareError);

        await closing;

        async Task ConnectThenCloseAsync()
        {
            try
            {
                // Goes on right where the attempt fails, like an app without a synchronization context
                await ConnectAsync(adapter).ConfigureAwait(false);
            }
            catch (BleConnectException)
            {
#pragma warning disable xUnit1031 // Blocking is what this test is about
                adapter.DisposeAsync().AsTask().Wait((int)Watchdog.TotalMilliseconds, Token).ShouldBeTrue();
#pragma warning restore xUnit1031
            }
        }
    }

    [Fact]
    public async Task WhileOpening_IsTransient()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Read_Buffer_Size_V1, _ => [HardwareError]);

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(
            HciAdapter.OpenAsync(controller).WaitAsync(Watchdog, Token)
        );

        exception.IsTransient.ShouldBeTrue();
    }

    /// <summary> It is not told apart from one of this session: the next attempt finds a clean controller </summary>
    [Fact]
    public async Task FromBeforeTheReset_FailsTheOpening_AndIsTransient()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Reset, _ => [HardwareError, HciMessage.CommandCompleteEventToHost("01030C00")]);

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(
            HciAdapter.OpenAsync(controller).WaitAsync(Watchdog, Token)
        );

        exception.IsTransient.ShouldBeTrue();
    }

    private static async Task ShouldBeUnreachableAsync(Task connecting)
    {
        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(
            connecting.WaitAsync(Watchdog, Token)
        );
        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
    }

    private static Task<ConnectedPeripheral> ConnectAsync(BleAdapter adapter) =>
        adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);

    private static async Task ScanAsync(BleAdapter adapter)
    {
        await foreach (IGapAdvertisement _ in adapter.Observer.ScanAsync(Token)) { }
    }
}
