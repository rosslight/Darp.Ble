using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Opening, configuring and closing an HCI adapter </summary>
public sealed class AdapterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OpeningAnAdapter_SetsTheControllerUpAndItsRandomAddress()
    {
        await using var controller = new FakeController();
        IReadOnlyList<BleAdapterInfo> adapters = await HciAdapter.Manager(controller).EnumerateAdaptersAsync(Token);

        await using BleAdapter adapter = await adapters.ShouldHaveSingleItem().OpenAsync(Token);

        adapters[0].Name.ShouldBe("Fake controller");
        adapters[0].Backend.ShouldBe(BleBackends.HciHost);
        adapter.RandomAddress.ShouldBe(HciAdapter.Address);
        await Verifier.Verify(controller.Messages);
    }

    [Fact]
    public async Task ASerialPortTheUserMayNotOpen_FailsAsMissingPermission_ThatWaitingDoesNotFix()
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
            var manager = new BleManager(builder => builder.AddSerialHciHost(port));
            BleAdapterInfo adapter = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();

            BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => adapter.OpenAsync(Token));

            exception.Kind.ShouldBe(BleOpenErrorKind.MissingPermission);
            exception.IsTransient.ShouldBeFalse();
        }
        finally
        {
            File.Delete(port);
        }
    }

    [Fact]
    public async Task ASerialPortThatIsNotThere_FailsAsNotAvailable()
    {
        var manager = new BleManager(builder => builder.AddSerialHciHost("/dev/ttyThatIsNotThere"));
        BleAdapterInfo adapter = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => adapter.OpenAsync(Token));

        exception.Kind.ShouldBe(BleOpenErrorKind.NotAvailable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedSetupWhosePortDoesNotCloseEither_FailsOpeningWithTheSetupsFailure(bool includeAddresses)
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(HciOpCode.HCI_Reset, "01030C0C");
        var closingFailure = new IOException("The port does not close");
        var manager = new BleManager(
            builder =>
                builder
                    .ConfigureDiagnostics(options => options.IncludeAddresses = includeAddresses)
                    .AddHciHost(new UnclosableTransport(controller, closingFailure)),
            loggerFactory
        );
        BleAdapterInfo adapter = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => adapter.OpenAsync(Token));

        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
        loggerFactory
            .Entries.Single(entry => entry.EventId.Id == 2111)
            .Exception.ShouldBeSameAs(includeAddresses ? closingFailure : null);
    }

    [Fact]
    public async Task ClosingAnAdapterWhoseControllerFellSilent_CompletesAndClosesThePort()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using IAsyncEnumerator<IGapAdvertisement> scan = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        ValueTask<bool> scanning = scan.MoveNextAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
        await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: Token
        );
        controller.Hold(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
        controller.Hold(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE);
        controller.Hold(HciOpCode.HCI_LE_Remove_Advertising_Set);

        Task closing = adapter.DisposeAsync().AsTask();
        await HciAdapter.TimeOutAsync(closing, time);

        await closing.WaitAsync(TimeSpan.FromSeconds(5), Token);
        (await scanning).ShouldBeFalse();
        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task SettingTheRandomAddress_SendsItToTheController()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        var address = BleAddress.CreateRandomAddress((UInt48)0xC1C2C3C4C5C6);

        await adapter.SetRandomAddressAsync(address, Token);

        adapter.RandomAddress.ShouldBe(address);
        await Verifier.Verify(controller.Messages);
    }

    [Fact]
    public async Task ARandomAddressTheControllerRefuses_FailsTheChange_AndKeepsTheAddressInUse()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        // Command Disallowed, e.g. while the controller scans
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Random_Address, "0105200C");

        BleException exception = await Should.ThrowAsync<BleException>(() =>
            adapter.SetRandomAddressAsync(BleAddress.CreateRandomAddress((UInt48)0xC1C2C3C4C5C6), Token)
        );

        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
        adapter.RandomAddress.ShouldBe(HciAdapter.Address);
    }

    [Theory]
    [InlineData(HciOpCode.HCI_Reset, "01030C0C")]
    [InlineData(HciOpCode.HCI_Set_Event_Mask, "01010C0C")]
    [InlineData(HciOpCode.HCI_LE_Set_Event_Mask, "0101200C")]
    [InlineData(HciOpCode.HCI_LE_Read_Buffer_Size_V1, "0102200CFB0003")]
    // The status alone, without the sizes
    [InlineData(HciOpCode.HCI_LE_Read_Buffer_Size_V1, "0102200C")]
    [InlineData(HciOpCode.HCI_Read_Local_Version_Information, "0101100C")]
    [InlineData(HciOpCode.HCI_LE_Set_Random_Address, "0105200C")]
    [InlineData(HciOpCode.HCI_LE_READ_MAXIMUM_ADVERTISING_DATA_LENGTH, "013A200C0000")]
    internal async Task ASetupCommandTheControllerRejects_FailsOpening(HciOpCode opCode, string rejection)
    {
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(opCode, rejection);

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => HciAdapter.OpenAsync(controller));

        exception.Kind.ShouldBe(BleOpenErrorKind.NotAvailable);
        exception.IsTransient.ShouldBeFalse();
        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
    }

    [Fact]
    public async Task AnAcceptedCommandWhoseAnswerIsCutShort_FailsOpening()
    {
        await using var controller = new FakeController();
        // The status alone, without the buffer sizes
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Buffer_Size_V1, "01022000");

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() =>
            HciAdapter.OpenAsync(controller).WaitAsync(TimeSpan.FromSeconds(5), Token)
        );

        exception.ToString().ShouldContain("could not be read");
    }

    [Fact]
    public async Task AResetRefusedWithACommandStatus_FailsOpeningAtOnce()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Reset, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Reset, HciCommandStatus.CommandDisallowed)]
        );

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() =>
            HciAdapter.OpenAsync(controller).WaitAsync(TimeSpan.FromSeconds(5), Token)
        );

        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
    }

    [Theory]
    [InlineData(HciOpCode.HCI_Reset)]
    [InlineData(HciOpCode.HCI_LE_READ_MAXIMUM_ADVERTISING_DATA_LENGTH)]
    internal async Task APortErrorDuringTheSetup_IsTransient(HciOpCode opCode)
    {
        await using var controller = new FakeController();
        controller.Answer(opCode, _ => throw new IOException("The port is busy"));

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => HciAdapter.OpenAsync(controller));

        exception.IsTransient.ShouldBeTrue();
    }

    [Theory]
    [InlineData("01242001")]
    [InlineData("0124200C")]
    internal async Task WritingTheSuggestedDefaultDataLength_MayBeRefused(string rejection)
    {
        const HciOpCode opCode = HciOpCode.HCI_LE_Write_Suggested_Default_Data_Length;
        await using var controller = new FakeController();
        // Controllers answer an unknown command with either event
        controller.AnswerCommandComplete(opCode, rejection);
        await using (await HciAdapter.OpenAsync(controller)) { }
        await using var other = new FakeController();
        other.Answer(opCode, _ => [FakeController.CommandStatus(opCode, HciCommandStatus.UnknownHciCommand)]);

        await using BleAdapter adapter = await HciAdapter.OpenAsync(other);

        adapter.RandomAddress.ShouldBe(HciAdapter.Address);
    }

    /// <summary> What becomes of the controller while it has the command it may refuse </summary>
    public enum Loss
    {
        NoAnswer,
        UnreadableAnswer,
        PortError,
        HardwareError,
        BytesThatAreNoPacket,
    }

    /// <summary> Only a refusal is fine: without an answer the controller is lost, whatever the command was for </summary>
    [Theory]
    [InlineData(Loss.NoAnswer, true)]
    [InlineData(Loss.UnreadableAnswer, false)]
    [InlineData(Loss.PortError, true)]
    [InlineData(Loss.HardwareError, true)]
    [InlineData(Loss.BytesThatAreNoPacket, true)]
    public async Task LosingTheControllerAtACommandItMayRefuse_FailsOpening(Loss loss, bool isTransient)
    {
        const HciOpCode opCode = HciOpCode.HCI_LE_Write_Suggested_Default_Data_Length;
        await using var controller = new FakeController();
        controller.Hold(opCode);
        var time = new FakeTimeProvider();
        Task<BleAdapter> opening = HciAdapter.OpenAsync(controller, time);
        await controller.WaitForCommandAsync(opCode);

        switch (loss)
        {
            case Loss.NoAnswer:
                await HciAdapter.TimeOutAsync(opening, time);
                break;
            case Loss.UnreadableAnswer:
                await controller.PushAsync(HciMessage.CommandCompleteEventToHost("012420"));
                break;
            case Loss.PortError:
                controller.Fail(new IOException("The port is gone"));
                break;
            case Loss.HardwareError:
                await controller.PushAsync(HciMessage.EventToHost(HciEventCode.HCI_Hardware_Error, [0x01]));
                break;
            case Loss.BytesThatAreNoPacket:
                controller.Fail(new InvalidH4PacketTypeException((HciPacketType)0x20, []));
                break;
        }

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(opening.WithWatchdog());
        exception.Kind.ShouldBe(BleOpenErrorKind.NotAvailable);
        exception.IsTransient.ShouldBe(isTransient);
        exception.NativeCode.ShouldBeNull();
        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task AControllerWithoutAnyAclBuffers_FailsOpening()
    {
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Buffer_Size_V1, "01022000000000");
        controller.AnswerCommandComplete(HciOpCode.HCI_Read_Buffer_Size, "0105100000000000000000");

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => HciAdapter.OpenAsync(controller));

        exception.Kind.ShouldBe(BleOpenErrorKind.NotAvailable);
    }

    /// <summary> A transport that does not take a packet has failed, so the adapter is lost </summary>
    [Fact]
    public async Task ACommandTheTransportRefuses_IsTheEndOfTheAdapter()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        var address = BleAddress.CreateRandomAddress((UInt48)0xC1C2C3C4C5C6);
        controller.Answer(HciOpCode.HCI_LE_Set_Random_Address, _ => throw new IOException("The port is busy"));
        controller.StartRecording();

        await Should.ThrowAsync<BleException>(() => adapter.SetRandomAddressAsync(address, Token));

        (await adapter.Closed.WithWatchdog()).ShouldNotBeNull().Message.ShouldContain("The port is busy");
        await Should.ThrowAsync<BleException>(() => adapter.SetRandomAddressAsync(address, Token));
        controller.Commands.ShouldBe([HciOpCode.HCI_LE_Set_Random_Address]);
    }

    [Fact]
    public async Task AControllerThatDoesNotAnswer_FailsOpeningAfterTheCommandTimeout_OnTheManagersClock()
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Reset);
        var time = new FakeTimeProvider();
        IReadOnlyList<BleAdapterInfo> adapters = await HciAdapter
            .Manager(controller, time)
            .EnumerateAdaptersAsync(Token);

        Task<BleAdapter> opening = adapters[0].OpenAsync(Token);
        time.Run(TimeSpan.FromSeconds(1.9));
        await Task.Delay(50, Token);
        opening.IsCompleted.ShouldBeFalse();
        time.Run(TimeSpan.FromSeconds(0.1));

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(opening.WithWatchdog());
        exception.Kind.ShouldBe(BleOpenErrorKind.NotAvailable);
        exception.IsTransient.ShouldBeTrue();
        exception.GetBaseException().ShouldBeOfType<TimeoutException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingWhileACommandIsUnanswered_EndsTheOpeningAsCancelled_OnceTheCommandEnded(bool isAnswered)
    {
        // The last command of the setup, so no later one notices the cancellation
        const HciOpCode last = HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets;
        await using var controller = new FakeController();
        controller.Hold(last);
        var time = new FakeTimeProvider();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        IReadOnlyList<BleAdapterInfo> adapters = await HciAdapter
            .Manager(controller, time)
            .EnumerateAdaptersAsync(Token);
        Task<BleAdapter> opening = adapters[0].OpenAsync(source.Token);
        await controller.WaitForCommandAsync(last);

        await source.CancelAsync();
        await Task.Delay(50, Token);
        opening.IsCompleted.ShouldBeFalse();
        if (isAnswered)
            await controller.PushAsync(HciMessage.CommandCompleteEventToHost("013B200004"));
        else
            await HciAdapter.TimeOutAsync(opening, time);

        (await Should.ThrowAsync<OperationCanceledException>(opening)).CancellationToken.ShouldBe(source.Token);
        controller.IsClosed.ShouldBeTrue();
    }

    /// <summary> A transport that works until it is closed </summary>
    private sealed class UnclosableTransport(ITransportLayer transport, Exception failure) : ITransportLayer
    {
        private readonly ITransportLayer _transport = transport;
        private readonly Exception _failure = failure;

        public void Enqueue(IHciPacket packet) => _transport.Enqueue(packet);

        public ValueTask InitializeAsync(
            Action<HciPacket> onReceived,
            Action<Exception> onError,
            CancellationToken cancellationToken
        ) => _transport.InitializeAsync(onReceived, onError, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.FromException(_failure);
    }
}
