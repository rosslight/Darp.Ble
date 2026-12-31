using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Advertising sets on an HCI controller </summary>
public sealed class AdvertisingTests
{
    private const HciOpCode Enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;

    private static readonly AdvertisingData Data = AdvertisingData.From(Convert.FromHexString("07FF4C0012020000"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Advertising_ConfiguresAndStartsASet_AndDisposingRemovesIt()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        await set.DisposeAsync();

        set.RandomAddress.ShouldBe(HciAdapter.Address);
        await Verifier.Verify(controller.Messages);
    }

    [Fact]
    public async Task EachSet_GetsAFreeHandle_AsLongAsTheControllerHasOne()
    {
        await using var controller = new FakeController();
        // Two sets
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets, "013B200002");
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        AdvertisingSet first = await CreateAsync(adapter);
        await using AdvertisingSet second = await CreateAsync(adapter);
        await Should.ThrowAsync<BleException>(() => CreateAsync(adapter));
        await first.DisposeAsync();
        await using AdvertisingSet third = await CreateAsync(adapter);

        // The handle is the first parameter
        Sent(controller, HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1)
            .Select(parameters => parameters[..2])
            .ShouldBe(["00", "01", "00"]);
    }

    [Fact]
    public async Task ASetTheControllerNeitherConfiguresNorRemoves_FailsWithWhyItCouldNotBeCreated()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        // Memory Capacity Exceeded for the data, Command Disallowed for the removal
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_DATA, "01372007");
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Remove_Advertising_Set, "013C200C");

        BleException exception = await Should.ThrowAsync<BleException>(() => CreateAsync(adapter));

        exception.NativeCode.ShouldBe(0x07);
    }

    [Theory]
    // Legacy advertising carries 31 bytes, also on a controller that takes 251
    [InlineData(BleEventType.AdvScanInd, "FB00", 31)]
    [InlineData(BleEventType.None, "2800", 40)]
    public async Task DataLongerThanTheControllerSends_AreRejected_WithoutACommand(
        BleEventType type,
        string controllerLimit,
        int longest
    )
    {
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(
            HciOpCode.HCI_LE_READ_MAXIMUM_ADVERTISING_DATA_LENGTH,
            "013A2000" + controllerLimit
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await CreateAsync(adapter, type, OfLength(longest), OfLength(longest));
        AdvertisingData tooLong = OfLength(longest + 1);
        controller.StartRecording();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => CreateAsync(adapter, type, tooLong));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => CreateAsync(adapter, type, Data, tooLong));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => set.SetAdvertisingDataAsync(tooLong, Token));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => set.SetScanResponseDataAsync(tooLong, Token));

        controller.Commands.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(20, "200000")]
    [InlineData(10485759.375, "FFFFFF")]
    public async Task TheShortestAndTheLongestInterval_AreSentInTheControllersUnit(double milliseconds, string sent)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        await using AdvertisingSet set = await StartAsync(adapter, interval: TimeSpan.FromMilliseconds(milliseconds));

        // The handle and the event properties, then the shortest and the longest interval
        Sent(controller, HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1)
            .ShouldHaveSingleItem()[6..18]
            .ShouldBe(sent + sent);
    }

    [Theory]
    [InlineData(19.9, 1000)]
    [InlineData(1000, 10485760)]
    public async Task IntervalsNoControllerCanDo_AreRejected_WithoutACommand(double shortest, double longest)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter);
        AdvertisingParameters outside = set.Parameters with
        {
            MinPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(shortest),
            MaxPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(longest),
        };
        controller.StartRecording();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(outside, Token)
        );

        // Also not the stop of the set, which goes on
        controller.Commands.ShouldBeEmpty();
    }

    /// <summary> The controller reports the link and the end of the set it came through in either order </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASetThatACentralConnectedThrough_StartsAgainOnceItLeft(bool setEndsBeforeTheLink)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: true);
        var central = new FakeCentral(controller, 0x0001);

        if (setEndsBeforeTheLink)
            await central.EndSetAsync(advertisingHandle: 0);
        await central.ConnectAsync(advertisingHandle: setEndsBeforeTheLink ? null : (byte)0);
        // A start before the central left would not be recorded, and none would follow
        controller.StartRecording();
        await central.DisconnectAsync();
        await controller.WaitForCommandAsync(Enable, occurrence: 2);

        // Off, then on
        Sent(controller, Enable).Select(parameters => parameters[..2]).ShouldBe(["00", "01"]);
    }

    [Fact]
    public async Task ClosingAnAdapterThatLostItsController_WhileItAdvertised_DoesNotThrow()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await StartAsync(adapter);

        controller.Fail(new IOException("The serial port is gone"));

        await adapter.DisposeAsync().AsTask().WithWatchdog();
    }

    private static Task<AdvertisingSet> CreateAsync(
        BleAdapter adapter,
        BleEventType type = BleEventType.AdvNonConnInd,
        AdvertisingData? data = null,
        AdvertisingData? scanResponse = null
    ) =>
        adapter.Broadcaster.CreateAdvertisingSetAsync(
            new AdvertisingParameters { Type = type },
            data ?? Data,
            scanResponse,
            Token
        );

    private static Task<AdvertisingSet> StartAsync(
        BleAdapter adapter,
        BleEventType type = BleEventType.AdvInd,
        TimeSpan? interval = null,
        bool autoRestart = false
    ) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            Data,
            interval ?? TimeSpan.FromMilliseconds(100),
            type,
            autoRestart: autoRestart,
            cancellationToken: Token
        );

    /// <summary> One section that fills the length </summary>
    private static AdvertisingData OfLength(int length) =>
        AdvertisingData.From((byte[])[(byte)(length - 1), 0xFF, .. new byte[length - 2]]);

    /// <summary> The parameters of each command of the kind the host sent, as hex </summary>
    private static IEnumerable<string> Sent(FakeController controller, HciOpCode opCode) =>
        controller
            .Messages.Where(message =>
                message is { Direction: HciDirection.HostToController, Type: HciPacketType.HciCommand }
            )
            .Where(message => BitConverter.ToUInt16(message.PduBytes) == (ushort)opCode)
            .Select(message => Convert.ToHexString(message.PduBytes.AsSpan(3)));
}
