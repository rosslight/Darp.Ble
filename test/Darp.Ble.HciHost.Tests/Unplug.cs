using Darp.Ble.HciHost.Tests.Fakes;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Takes the transport away at the end of a test, so closing the adapter waits for nothing, also after a failure </summary>
internal sealed class Unplug(FakeController controller) : IDisposable
{
    private readonly FakeController _controller = controller;

    public void Dispose() => _controller.Fail(new IOException("The dongle was unplugged"));
}
