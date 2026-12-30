using System.Runtime.CompilerServices;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Fakes;

/// <summary> Opens an HCI adapter over a fake controller, through the public API </summary>
internal static class HciAdapter
{
    public static readonly BleAddress Address = BleAddress.CreateRandomAddress((UInt48)0xE0C5AA968B6E);
    public static readonly BleAddress Peer = BleAddress.CreateRandomAddress((UInt48)0x112233445566);

    public static BleManager Manager(
        FakeController controller,
        TimeProvider? time = null,
        Action<HciHostOptions>? configure = null,
        ILoggerFactory? loggerFactory = null,
        bool includeAddresses = true
    ) =>
        new(
            builder =>
                builder
                    .ConfigureDiagnostics(options => options.IncludeAddresses = includeAddresses)
                    .AddHciHost(controller, options =>
                    {
                        options.Name = "Fake controller";
                        options.RandomAddress = Address;
                        configure?.Invoke(options);
                    }),
            loggerFactory,
            time ?? new FakeTimeProvider()
        );

    public static async Task<BleAdapter> OpenAsync(
        FakeController controller,
        TimeProvider? time = null,
        Action<HciHostOptions>? configure = null,
        ILoggerFactory? loggerFactory = null,
        bool includeAddresses = true
    )
    {
        IReadOnlyList<BleAdapterInfo> adapters = await Manager(
                controller,
                time,
                configure,
                loggerFactory,
                includeAddresses
            )
            .EnumerateAdaptersAsync(TestContext.Current.CancellationToken);
        BleAdapter adapter = await adapters[0].OpenAsync(TestContext.Current.CancellationToken);
        controller.StartRecording();
        return adapter;
    }

    /// <summary> The controller reports the end of an advertising set, by default because a central connected through it </summary>
    public static HciMessage SetTerminated(
        byte advertisingHandle,
        ushort connectionHandle,
        HciCommandStatus status = HciCommandStatus.Success
    ) =>
        HciMessage.LeEventToHost([
            0x12,
            (byte)status,
            advertisingHandle,
            (byte)connectionHandle,
            (byte)(connectionHandle >> 8),
            0x00,
        ]);

    /// <summary> The controller reports the link as up </summary>
    public static HciMessage ConnectionComplete(
        ushort handle,
        HciCommandStatus status = HciCommandStatus.Success,
        HciLeConnectionRole role = HciLeConnectionRole.Central,
        BleAddress? peer = null
    ) =>
        HciMessages.HciLeEnhancedConnectionCompleteEvent(
            handle,
            role,
            (byte)(peer ?? Peer).Type,
            (peer ?? Peer).Value,
            connectionInterval: 0x0050,
            peripheralLatency: 0x0000,
            supervisionTimeout: 0x0048,
            status: status
        );

    /// <summary> Asks the adapter to connect and waits until the controller has the attempt </summary>
    /// <param name="adapter"> The adapter </param>
    /// <param name="controller"> The controller of the adapter </param>
    /// <param name="peer"> Whom to connect to; <see cref="Peer"/> when null </param>
    /// <param name="cancellationToken"> Cancels the attempt; the one of the test when null </param>
    /// <returns> The attempt; the test tells what becomes of it </returns>
    public static async Task<Task<ConnectedPeripheral>> StartConnectingAsync(
        BleAdapter adapter,
        FakeController controller,
        BleAddress? peer = null,
        CancellationToken? cancellationToken = null
    )
    {
        const HciOpCode connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
        int earlier = controller.Commands.Count(opCode => opCode is connect);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            peer ?? Peer,
            cancellationToken: cancellationToken ?? TestContext.Current.CancellationToken
        );
        await controller.WaitForCommandAsync(connect, earlier + 1);
        return connecting;
    }

    /// <summary> Connects to <see cref="Peer"/>; the peripheral agrees on the given MTU and answers nothing else </summary>
    public static async Task<ConnectedPeripheral> ConnectAsync(
        BleAdapter adapter,
        FakeController controller,
        ushort handle = 0x0001,
        ushort serverMtu = 65
    )
    {
        Task<ConnectedPeripheral> connecting = await StartConnectingAsync(adapter, controller);
        await controller.PushAsync(ConnectionComplete(handle));
        await controller.ReadAclAsync(TestContext.Current.CancellationToken).AsTask().WithWatchdog();
        await controller.PushAsync(HciMessages.AttExchangeMtuResponse(handle, serverMtu));
        return await connecting;
    }

    /// <summary> Connects to <see cref="Peer"/>, which is the given peripheral </summary>
    public static async Task<ConnectedPeripheral> ConnectAsync(
        BleAdapter adapter,
        FakeController controller,
        FakePeripheral peripheral
    )
    {
        Task<ConnectedPeripheral> connecting = await StartConnectingAsync(adapter, controller);
        await controller.PushAsync(ConnectionComplete(peripheral.Handle));
        return await connecting;
    }

    /// <summary> Waits until the adapter knows the central with the address, or the first one when none is given </summary>
    public static async Task<ConnectedCentral> WaitForCentralAsync(BleAdapter adapter, BleAddress? address = null)
    {
        ConnectedCentral? connected = null;
        await Watchdog.UntilAsync(
            () =>
            {
                connected = adapter.Peripheral.ConnectedCentrals.FirstOrDefault(central =>
                    address is null || central.Address == address
                );
                return connected is not null;
            },
            awaited: address is null ? "a central" : $"the central {address}"
        );
        return connected.ShouldNotBeNull();
    }

    /// <summary>
    /// Lets every wait for the controller time out until the operation ended, however many follow each other. Also for a
    /// single one that another thread starts: the test sees a command before the time for its answer runs.
    /// Fails when the operation does not end; what it threw is left to the caller
    /// </summary>
    public static async Task TimeOutAsync(
        Task operation,
        FakeTimeProvider time,
        [CallerArgumentExpression(nameof(operation))] string awaited = ""
    )
    {
        const int steps = 500;
        TimeSpan step = TimeSpan.FromSeconds(0.2);
        // In small steps: on a busy machine the host needs a while to handle an answer, in which the next command must not
        // time out
        for (var i = 0; i < steps && !operation.IsCompleted; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
            time.Advance(step);
        }
        // Only what still runs on a busy machine may end now
        await Watchdog.UntilAsync(
            () => operation.IsCompleted,
            awaited: $"{awaited} to end after {(steps * step).TotalSeconds:0} s of fake time"
        );
    }
}
