using System.Net.Sockets;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Opening an adapter: the setup of its controller, and what an app gets when that fails </summary>
public sealed class OpeningTests
{
    private const HciOpCode Reset = HciOpCode.HCI_Reset;
    private const HciOpCode ReadBufferSize = HciOpCode.HCI_LE_Read_Buffer_Size_V1;

    // The controller may refuse this one
    private const HciOpCode Optional = HciOpCode.HCI_LE_Write_Suggested_Default_Data_Length;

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

    [Theory]
    [InlineData(Reset, HciEventCode.HCI_Command_Complete, "01030C0C")]
    [InlineData(Reset, HciEventCode.HCI_Command_Status, "0C01030C")]
    // The status alone, without the sizes
    [InlineData(ReadBufferSize, HciEventCode.HCI_Command_Complete, "0102200C")]
    internal async Task ASetupCommandTheControllerRefuses_FailsOpening(
        HciOpCode opCode,
        HciEventCode answer,
        string refusal
    )
    {
        await using var controller = new FakeController();
        controller.Answer(opCode, _ => [HciMessage.EventToHost(answer, Convert.FromHexString(refusal))]);

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(
            HciAdapter.OpenAsync(controller).WithWatchdog()
        );

        exception.Kind.ShouldBe(BleOpenErrorKind.NotAvailable);
        exception.IsTransient.ShouldBeFalse();
        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task AControllerThatDoesNotKnowTheDefaultDataLength_Opens()
    {
        await using var controller = new FakeController();
        controller.Answer(Optional, _ => [FakeController.CommandStatus(Optional, HciCommandStatus.UnknownHciCommand)]);

        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        adapter.RandomAddress.ShouldBe(HciAdapter.Address);
    }

    /// <summary> Only a refusal is fine: without an answer the controller is lost, also at a command it may refuse </summary>
    [Theory]
    [InlineData(Reset, Loss.NoAnswer, true)]
    // From before the reset; the next attempt finds a clean controller
    [InlineData(Reset, Loss.HardwareError, true)]
    [InlineData(Optional, Loss.UnreadableAnswer, false)]
    [InlineData(Optional, Loss.PortError, true)]
    [InlineData(Optional, Loss.CommandNotTaken, true)]
    internal async Task LosingTheController_FailsOpening(HciOpCode opCode, Loss loss, bool isTransient)
    {
        await using var controller = new FakeController();
        controller.LoseAt(opCode, loss);
        var time = new FakeTimeProvider();

        Task<BleAdapter> opening = HciAdapter.OpenAsync(controller, time);
        if (loss is Loss.NoAnswer)
            await HciAdapter.TimeOutAsync(opening, time);

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(opening.WithWatchdog());
        exception.Kind.ShouldBe(BleOpenErrorKind.NotAvailable);
        exception.IsTransient.ShouldBe(isTransient);
        exception.NativeCode.ShouldBeNull();
        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task CancellingWhileACommandIsUnanswered_EndsTheOpening_OnceTheControllerAnswered()
    {
        // The last command of the setup, so no later one notices the cancellation
        const HciOpCode last = HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets;
        await using var controller = new FakeController();
        controller.Hold(last);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        IReadOnlyList<BleAdapterInfo> adapters = await HciAdapter.Manager(controller).EnumerateAdaptersAsync(Token);
        Task<BleAdapter> opening = adapters[0].OpenAsync(source.Token);
        await controller.WaitForCommandAsync(last);

        await source.CancelAsync();
        opening.IsCompleted.ShouldBeFalse();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("013B200004"));

        var exception = await Should.ThrowAsync<OperationCanceledException>(opening.WithWatchdog());
        exception.CancellationToken.ShouldBe(source.Token);
        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task CancellingWhileTheAppOpensItsStream_EndsTheOpeningAsCancelled()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        BleAdapterInfo info = await AdapterAsync(async token =>
        {
            using var own = CancellationTokenSource.CreateLinkedTokenSource(token);
            await source.CancelAsync();
            await Task.Delay(Timeout.Infinite, own.Token);
            return Stream.Null;
        });

        var exception = await Should.ThrowAsync<OperationCanceledException>(info.OpenAsync(source.Token));

        exception.CancellationToken.ShouldBe(source.Token);
    }

    [Fact]
    public async Task ABleOpenExceptionOfTheApp_ReachesTheCallerAsItIs()
    {
        var failure = new BleOpenException(BleOpenErrorKind.MissingPermission, "Not allowed", false, null, null);
        BleAdapterInfo info = await AdapterAsync(_ => throw failure);

        (await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token))).ShouldBeSameAs(failure);
    }

    /// <summary> Whether another try makes sense is only known for some exceptions; a function that knows more throws a <see cref="BleOpenException"/> </summary>
    public static TheoryData<Exception, bool> OtherFailures =>
        new()
        {
            { new SocketException((int)SocketError.ConnectionRefused), false },
            { new IOException("The connection broke"), true },
            { new InvalidOperationException("Not connected", new TimeoutException()), true },
        };

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task AnotherExceptionOfTheApp_IsTheCauseOfNotAvailable(Exception failure, bool isTransient)
    {
        BleAdapterInfo info = await AdapterAsync(_ => ValueTask.FromException<Stream>(failure));

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token));

        exception.Kind.ShouldBe(BleOpenErrorKind.NotAvailable);
        exception.IsTransient.ShouldBe(isTransient);
        exception.InnerException.ShouldBeSameAs(failure);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Timeout.Infinite)]
    // More than 30 days, which the timers of the waits for a command could not take
    [InlineData(30L * 24 * 60 * 60 * 1000 + 1)]
    public void ACommandTimeoutOutOfRange_IsRefused(long milliseconds)
    {
        TimeSpan timeout = TimeSpan.FromMilliseconds(milliseconds);

        Action<BleManagerBuilder>[] registrations =
        [
            builder => builder.AddHciHost(_ => new(Stream.Null), options => options.CommandTimeout = timeout),
            builder => builder.AddSerialHciHost("COM3", options => options.CommandTimeout = timeout),
            builder => builder.AddSerialHciHost(options => options.CommandTimeout = timeout),
        ];

        foreach (Action<BleManagerBuilder> register in registrations)
            Should.Throw<ArgumentOutOfRangeException>(() => new BleManager(register));
    }

    [Fact]
    public async Task AnAdapter_OpensAgain_AfterItWasClosed_LostItsController_OrFailedToOpen()
    {
        var closed = new ControllerStream();
        var lost = new ControllerStream();
        // A process that ended without closing left the rest of a packet behind
        var refusing = new ControllerStream();
        refusing.Push(0x20, 0x07, 0x00, 0x03);
        var last = new ControllerStream();
        var streams = new Queue<ControllerStream>([closed, lost, refusing, last]);
        BleAdapterInfo info = await AdapterAsync(_ => ValueTask.FromResult<Stream>(streams.Dequeue()));

        await (await info.OpenAsync(Token)).DisposeAsync();
        BleAdapter second = await info.OpenAsync(Token);
        lost.End();
        (await second.Closed.WithWatchdog()).ShouldNotBeNull();
        await second.DisposeAsync();
        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token));
        exception.IsTransient.ShouldBeTrue();
        BleAdapter third = await info.OpenAsync(Token);
        await third.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        third.Closed.IsCompleted.ShouldBeFalse();
        await third.DisposeAsync();

        new[] { closed, lost, refusing, last }.ShouldAllBe(stream => stream.CloseCount == 1);
    }

    /// <summary> The controller may still have a link and an answer of the session before, until its reset </summary>
    [Fact]
    public async Task WhatComesBeforeTheAnswerToTheReset_IsLoggedAndIgnored()
    {
        const ushort handle = 0x0001;
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        controller.Answer(Reset, _ =>
            [
                HciAdapter.ConnectionComplete(handle),
                HciMessages.AttToHost(handle, new AttExchangeMtuReq { ClientRxMtu = 100 }),
                // LE Set Random Address, and no room for a command
                HciMessage.CommandCompleteEventToHost("00052000"),
                HciMessage.CommandCompleteEventToHost("01030C00"),
            ]
        );

        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);

        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        controller.AclPackets.ShouldBeEmpty();
        logger
            .Entries.Where(entry => entry.Level >= LogLevel.Warning)
            .Select(entry => entry.EventId.Name)
            .ShouldBe(["PacketTransmissionWarning", "AclPacketWithoutConnection", "UnexpectedCommandAnswer"]);
    }

    [Fact]
    public async Task TheOptionsOfTheApp_ReachTheAdapter()
    {
        var time = new FakeTimeProvider();
        var controller = new ControllerStream();
        var manager = new BleManager(
            builder =>
                builder.AddHciHost(
                    _ => ValueTask.FromResult<Stream>(controller),
                    options =>
                    {
                        options.CommandTimeout = TimeSpan.FromSeconds(1);
                        options.IncludeGattService = false;
                    }
                ),
            timeProvider: time
        );
        await using BleAdapter adapter = await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);

        // The app hosts the Generic Attribute service itself, which is refused while the library does
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x1801), Token);
        controller.IsSilent = true;
        Task unanswered = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await Watchdog.UntilAsync(
            () => adapter.Closed.IsCompleted,
            step: () => time.Advance(TimeSpan.FromMilliseconds(100))
        );

        await Should.ThrowAsync<BleException>(unanswered.WithWatchdog());
        BleException lost = (await adapter.Closed).ShouldNotBeNull();
        lost.GetBaseException().Message.ShouldContain($"timeout {TimeSpan.FromSeconds(1)}");
    }

    private static async Task<BleAdapterInfo> AdapterAsync(Func<CancellationToken, ValueTask<Stream>> openStream)
    {
        var manager = new BleManager(builder => builder.AddHciHost(openStream));
        return (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();
    }
}
