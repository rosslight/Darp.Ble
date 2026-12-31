using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;

namespace Darp.Ble.HciHost.Tests;

/// <summary> How a controller is lost while it has a command </summary>
public enum Loss
{
    NoAnswer,
    UnreadableAnswer,
    HardwareError,
    PortError,
    CommandNotTaken,
}

internal static class LossExtensions
{
    /// <summary> Loses the controller at its next command of this kind; without an answer once the time for it ran out </summary>
    public static void LoseAt(this FakeController controller, HciOpCode opCode, Loss loss)
    {
        switch (loss)
        {
            case Loss.NoAnswer:
                controller.Hold(opCode);
                break;
            case Loss.UnreadableAnswer:
                // Without even a status
                string code = Convert.ToHexString(BitConverter.GetBytes((ushort)opCode));
                controller.AnswerCommandComplete(opCode, $"01{code}");
                break;
            case Loss.HardwareError:
                controller.Answer(opCode, _ => [HciMessage.EventToHost(HciEventCode.HCI_Hardware_Error, [0x01])]);
                break;
            case Loss.PortError:
                controller.Answer(opCode, command =>
                {
                    // Like a real transport, not on the thread that sends
                    _ = Task.Run(() => controller.Fail(new IOException("The dongle was unplugged")));
                    return [];
                });
                break;
            case Loss.CommandNotTaken:
                controller.Answer(opCode, _ => throw new IOException("The port is busy"));
                break;
        }
    }
}
