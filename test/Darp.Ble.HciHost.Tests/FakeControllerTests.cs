using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the other tests rely on: how the fake controller splits packets, and that waiting for it ends </summary>
public sealed class FakeControllerTests
{
    [Fact]
    public async Task OnlyAclPacketsLongerThanTheLimit_AreSplit()
    {
        await using var controller = new FakeController { AclToHostLength = 2 };
        List<string> received = [];
        ITransportLayer transport = controller;
        await transport.InitializeAsync(
            packet => received.Add(Convert.ToHexString(packet.Pdu)),
            _ => { },
            TestContext.Current.CancellationToken
        );

        // An empty start fragment, one that just fits, and a continuation of 5 bytes
        await controller.PushAsync(HciMessage.AclToHost(Convert.FromHexString("01200000")));
        await controller.PushAsync(HciMessage.AclToHost(Convert.FromHexString("012002000100")));
        await controller.PushAsync(HciMessage.AclToHost(Convert.FromHexString("0110050001004000AA")));

        string[] expected = ["01200000", "012002000100", "011002000100", "011002004000", "01100100AA"];
        received.ShouldBe(expected);
        controller.Messages.Select(message => Convert.ToHexString(message.PduBytes)).ShouldBe(expected);
    }

    /// <summary> Tests wait for commands without a limit of their own, so a host that never sends one must not hang them </summary>
    [Fact]
    public async Task AWaitForACommand_Fails_OnceTheHostClosesTheTransport()
    {
        var controller = new FakeController();
        ITransportLayer transport = controller;
        await transport.InitializeAsync(_ => { }, _ => { }, TestContext.Current.CancellationToken);
        transport.Enqueue(new HciCommandPacket<HciResetCommand>(default));
        Task waiting = controller.WaitForCommandAsync(HciOpCode.HCI_Reset, occurrence: 2);

        await transport.DisposeAsync();

        string message = (await Should.ThrowAsync<InvalidOperationException>(waiting.WithWatchdog())).Message;
        message.ShouldBe("The transport was closed before HCI_Reset number 2. The host sent: HCI_Reset");
        await controller.WaitForCommandAsync(HciOpCode.HCI_Reset).WithWatchdog();
    }
}
