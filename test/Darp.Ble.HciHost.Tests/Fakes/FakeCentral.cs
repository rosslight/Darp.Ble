using System.Buffers.Binary;
using System.Threading.Channels;
using Darp.Ble.Data;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Testing;

namespace Darp.Ble.HciHost.Tests.Fakes;

/// <summary> A central at the other end of a link to the adapter's peripheral role: sends ATT requests, gets the answers </summary>
internal sealed class FakeCentral
{
    private readonly FakeController _controller;
    private readonly ChannelReader<byte[]> _received;

    public FakeCentral(FakeController controller, ushort handle, BleAddress? address = null)
    {
        _controller = controller;
        Handle = handle;
        Address = address ?? BleAddress.CreateRandomAddress((UInt48)(0xA1A2A3A4A500UL + handle));
        _received = controller.ReadPdusOf(handle);
    }

    public ushort Handle { get; }

    public BleAddress Address { get; }

    /// <summary> The notifications the host sent, in order </summary>
    public List<(ushort Handle, byte[] Value)> Notifications { get; } = [];

    /// <summary> Connects to the adapter; through an advertising set when its handle is given </summary>
    public async Task ConnectAsync(byte? advertisingHandle = null)
    {
        await _controller.PushAsync(
            HciMessages.HciLeEnhancedConnectionCompleteEvent(
                Handle,
                HciLeConnectionRole.Peripheral,
                (byte)Address.Type,
                Address.Value,
                connectionInterval: 0x0028,
                peripheralLatency: 0x0000,
                supervisionTimeout: 0x01F4
            )
        );
        // The controller stops a connectable set once a central connected through it
        if (advertisingHandle is { } set)
            await EndSetAsync(set);
    }

    /// <summary> The controller reports the end of the advertising set this central connected through </summary>
    public Task EndSetAsync(byte advertisingHandle) =>
        _controller.PushAsync(HciAdapter.SetTerminated(advertisingHandle, Handle));

    /// <summary> Sends a request and returns the host's answer; notifications on the way are collected </summary>
    public async Task<byte[]> RequestAsync(params byte[] pdu)
    {
        await SendAsync(pdu);
        return await NextAnswerAsync();
    }

    /// <summary> The next PDU from the host that is not a notification </summary>
    public Task<byte[]> NextAnswerAsync() =>
        Watchdog.RunAsync(
            async token =>
            {
                while (true)
                {
                    byte[] received = await _received.ReadAsync(token);
                    if (!IsNotification(received))
                        return received;
                    Notifications.Add(ToNotification(received));
                }
            },
            $"an answer for the central on link 0x{Handle:X4}"
        );

    /// <summary> The next notification from the host </summary>
    public async Task<(ushort Handle, byte[] Value)> NextNotificationAsync()
    {
        if (Notifications.Count > 0)
        {
            (ushort, byte[]) first = Notifications[0];
            Notifications.RemoveAt(0);
            return first;
        }
        byte[] received = await Watchdog.RunAsync(
            token => _received.ReadAsync(token).AsTask(),
            $"a notification for the central on link 0x{Handle:X4}"
        );
        return IsNotification(received)
            ? ToNotification(received)
            : throw new InvalidOperationException($"Expected a notification, got {Convert.ToHexString(received)}");
    }

    /// <summary> Whether the host sent anything this central did not read yet </summary>
    public bool HasPending => _received.TryPeek(out _) || Notifications.Count > 0;

    /// <summary> Sends an ATT PDU to the host </summary>
    public Task SendAsync(params byte[] pdu) => _controller.PushAsync(HciMessages.AttToHost(Handle, pdu));

    /// <summary> The central takes the link down </summary>
    public Task DisconnectAsync(HciCommandStatus reason = HciCommandStatus.RemoteUserTerminatedConnection) =>
        _controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle, reason));

    private static bool IsNotification(byte[] pdu) => pdu[0] == (byte)AttOpCode.ATT_HANDLE_VALUE_NTF;

    private static (ushort Handle, byte[] Value) ToNotification(byte[] pdu) =>
        (BinaryPrimitives.ReadUInt16LittleEndian(pdu.AsSpan(1)), pdu[3..]);
}
