using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Verify;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the other tests rely on the fake controller for </summary>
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

    [Fact]
    public async Task APacketAfterAFailureOrTheDisposal_IsRefused()
    {
        var failed = new FakeController();
        var closed = new FakeController();
        await ((IAsyncDisposable)closed).DisposeAsync();
        failed.Fail(new IOException("The port is gone"));

        foreach (FakeController controller in (FakeController[])[failed, closed])
        {
            ITransportLayer transport = controller;
            Should.Throw<InvalidOperationException>(() =>
                transport.Enqueue(new HciCommandPacket<HciResetCommand>(default))
            );
            controller.Commands.ShouldBeEmpty();
        }
    }
}
