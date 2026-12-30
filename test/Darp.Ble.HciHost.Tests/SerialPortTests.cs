using Darp.Ble.Hci;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Controllers on a serial port, with the quirks of real ports </summary>
public sealed class SerialPortTests
{
    private const string NoPseudoTerminals = "Windows has no pseudo terminals that are serial ports";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task APortTheUserMayNotOpen_FailsAsMissingPermission_ThatWaitingDoesNotFix()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "A privileged process may open any port");
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows does not deny a serial port by file permissions");
            return;
        }
        string port = Path.GetTempFileName();
        File.SetUnixFileMode(port, UnixFileMode.None);
        try
        {
            BleOpenException exception = await FailToOpenAsync(port);

            exception.Kind.ShouldBe(BleOpenErrorKind.MissingPermission);
            exception.IsTransient.ShouldBeFalse();
        }
        finally
        {
            File.Delete(port);
        }
    }

    [Fact]
    public async Task APortThatIsNotThere_FailsAsNotAvailable() =>
        (await FailToOpenAsync("/dev/ttyThatIsNotThere")).Kind.ShouldBe(BleOpenErrorKind.NotAvailable);

    [Fact]
    public async Task ADeviceThatGoesAway_IsReported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoPseudoTerminals);
        using var terminal = new PseudoTerminal();
        Stream port = SerialHciPort.Open(terminal.PortName);
        await using var transport = new H4TransportLayer(port, HciSettings.Default, null);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await transport.InitializeAsync(_ => received.TrySetResult(), _ => failed.TrySetResult(), Token);
        terminal.Write([0x04, 0x10, 0x00]);
        await received.Task.WithWatchdog();

        terminal.Dispose();

        await failed.Task.WithWatchdog();
    }

    /// <summary> <see cref="System.IO.Ports.SerialPort.Close"/> would wait on Linux until the device took everything </summary>
    [Fact]
    public async Task ClosingAPortWhoseDeviceTakesNoData_Returns()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoPseudoTerminals);
        using var terminal = new PseudoTerminal();
        Stream port = SerialHciPort.Open(terminal.PortName);
        Task write = port.WriteAsync(new byte[1_000_000], Token).AsTask();
        // The write is under way, and more than the terminal holds is left of it
        await Task.Run(terminal.ReadByte, Token).WithWatchdog();

        await Task.Run(port.Dispose, Token).WithWatchdog();

        await Should.ThrowAsync<Exception>(write.WithWatchdog());
    }

    private static async Task<BleOpenException> FailToOpenAsync(string port)
    {
        var manager = new BleManager(builder => builder.AddSerialHciHost(port));
        BleAdapterInfo adapter = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();
        return await Should.ThrowAsync<BleOpenException>(() => adapter.OpenAsync(Token));
    }
}
