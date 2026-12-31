using System.Runtime.CompilerServices;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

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
        BleAddress? peer = null,
        ushort interval = 0x0050,
        ushort latency = 0x0000,
        ushort supervisionTimeout = 0x0048
    ) =>
        HciMessages.HciLeEnhancedConnectionCompleteEvent(
            handle,
            role,
            (byte)(peer ?? Peer).Type,
            (peer ?? Peer).Value,
            connectionInterval: interval,
            peripheralLatency: latency,
            supervisionTimeout: supervisionTimeout,
            status: status
        );

    /// <summary> The controller reports the link with the first LE Connection Complete event, which older controllers only have </summary>
    public static HciMessage FirstConnectionComplete(
        ushort handle,
        HciCommandStatus status = HciCommandStatus.Success,
        HciLeConnectionRole role = HciLeConnectionRole.Central,
        BleAddress? peer = null
    )
    {
        BleAddress address = peer ?? Peer;
        ulong value = address.Value.ToUInt64();
        return HciMessage.LeEventToHost([
            0x01,
            (byte)status,
            (byte)handle,
            (byte)(handle >> 8),
            (byte)role,
            (byte)address.Type,
            (byte)value,
            (byte)(value >> 8),
            (byte)(value >> 16),
            (byte)(value >> 24),
            (byte)(value >> 32),
            (byte)(value >> 40),
            // Interval 100 ms, latency 0, supervision timeout 720 ms, clock accuracy 500 ppm
            0x50,
            0x00,
            0x00,
            0x00,
            0x48,
            0x00,
            0x00,
        ]);
    }

    /// <summary> Connects to <see cref="Peer"/>; the peripheral agrees on the given MTU </summary>
    public static async Task<ConnectedPeripheral> ConnectAsync(
        BleAdapter adapter,
        FakeController controller,
        ushort handle = 0x0001,
        ushort serverMtu = 65
    )
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(Peer, cancellationToken: token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        await controller.PushAsync(ConnectionComplete(handle));
        await controller.ReadAclAsync(token).AsTask().WithWatchdog();
        await controller.PushAsync(HciMessages.AttExchangeMtuResponse(handle, serverMtu));
        return await connecting;
    }

    /// <summary> Connects to <see cref="Peer"/> and lets the peripheral answer from then on </summary>
    public static async Task<ConnectedPeripheral> ConnectAsync(
        BleAdapter adapter,
        FakeController controller,
        FakePeripheral peripheral
    )
    {
        _ = FakePeripheral.ServeAsync(controller, peripheral);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            Peer,
            cancellationToken: TestContext.Current.CancellationToken
        );
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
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
