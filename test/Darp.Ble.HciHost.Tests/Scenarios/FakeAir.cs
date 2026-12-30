using System.Threading.Channels;
using Darp.Ble.Data;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Tests.Fakes;

namespace Darp.Ble.HciHost.Tests.Scenarios;

/// <summary> Two fake controllers in range of each other: the one connects to the advertising set of the other </summary>
internal sealed class FakeAir : IAsyncDisposable
{
    private const ushort Link = 0x0001;

    public FakeAir(BleAddress centralAddress)
    {
        Central.Answer(HciOpCode.HCI_LE_Extended_Create_Connection_V1, command => Connect(command, centralAddress));
        Central.Answer(HciOpCode.HCI_Disconnect, _ => Disconnect(Host));
        Host.Answer(HciOpCode.HCI_Disconnect, _ => Disconnect(Central));
        _ = CarryAsync(Central, Host);
        _ = CarryAsync(Host, Central);
    }

    /// <summary> The controller of the adapter that connects </summary>
    public FakeController Central { get; } = new();

    /// <summary> The controller of the adapter that advertises </summary>
    public FakeController Host { get; } = new();

    private HciMessage[] Connect(HciMessage command, BleAddress centralAddress)
    {
        // Opcode (2), length, filter policy, own address type; then the type and the address of the peer
        byte[] pdu = command.PduBytes;
        var peer = new BleAddress((BleAddressType)pdu[5], (UInt48)BitConverter.ToUInt64([.. pdu.AsSpan(6, 6), 0, 0]));
        // The connection ends the set it came through
        _ = Host.PushAsync(
            HciAdapter.ConnectionComplete(Link, role: HciLeConnectionRole.Peripheral, peer: centralAddress)
        );
        _ = Host.PushAsync(HciAdapter.SetTerminated(0, Link));
        return
        [
            FakeController.CommandStatus(HciOpCode.HCI_LE_Extended_Create_Connection_V1),
            HciAdapter.ConnectionComplete(Link, peer: peer),
        ];
    }

    private static HciMessage[] Disconnect(FakeController other)
    {
        _ = other.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Link));
        return
        [
            FakeController.CommandStatus(HciOpCode.HCI_Disconnect),
            HciMessages.HciDisconnectionCompleteEvent(Link, HciCommandStatus.ConnectionTerminatedByLocalHost),
        ];
    }

    private static async Task CarryAsync(FakeController from, FakeController to)
    {
        try
        {
            while (true)
            {
                byte[] packet = (await from.ReadAclAsync(CancellationToken.None)).PduBytes;
                // The boundary flag says that a frame starts: 00 from a host, 10 to a host
                bool isStart = (packet[1] & 0x30) is 0x00;
                _ = to.PushAsync(
                    HciMessage.AclToHost([packet[0], isStart ? (byte)(packet[1] | 0x20) : packet[1], .. packet[2..]])
                );
            }
        }
        catch (ChannelClosedException)
        {
            // The controller was disposed
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ((IAsyncDisposable)Central).DisposeAsync();
        await ((IAsyncDisposable)Host).DisposeAsync();
    }
}
