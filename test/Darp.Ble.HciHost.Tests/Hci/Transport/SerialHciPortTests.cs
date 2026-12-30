using Darp.Ble.HciHost;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci.Transport;

/// <summary> A device that takes no data must not hold up closing its port </summary>
public sealed class SerialHciPortTests
{
    [Fact]
    public async Task ClosingAPortWhoseDeviceTakesNoData_Returns()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no pseudo terminals that are serial ports");
        using var terminal = new PseudoTerminal();
        Stream stream = SerialHciPort.Open(terminal.PortName);
        Task write = stream.WriteAsync(new byte[1_000_000], TestContext.Current.CancellationToken).AsTask();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        write.IsCompleted.ShouldBeFalse();

        await Task.Run(stream.Dispose, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Should.ThrowAsync<Exception>(() => write);
    }
}
