using System.Collections.Concurrent;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Every order in which a controller can report links, ends of the set and disconnections around the calls of the app </summary>
/// <remarks>
/// An order is a row of steps. A digit names the central:
/// <list type="bullet">
/// <item> <c>C0</c>: the central connects, which takes the set off air. Nothing is reported yet </item>
/// <item> <c>L0</c>, <c>E0</c>, <c>D0</c>: its link, the end of the set and its disconnection are reported </item>
/// <item> <c>R0</c>: the end is reported once more </item>
/// <item> <c>start(</c>, <c>stop(</c>, <c>change(</c>: the app calls the set. The controller answers the call at <c>)</c>, and a change has its two answers at <c>|</c> and <c>)</c> </item>
/// </list>
/// </remarks>
public sealed class AdvertisingSetOrderTests
{
    private static readonly AdvertisingData Data = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> The app and the controller agree on whether the set is on air, and go on doing so for the next centrals </summary>
    /// <remarks>
    /// Some orders look the same to the host as others in which another run ended, so the set may be judged wrongly after
    /// them; see <see cref="Simulation.IsAmbiguous"/>. The next start puts that right
    /// </remarks>
    [Theory]
    [InlineData(1, 1, 0, false)]
    [InlineData(1, 1, 0, true)]
    [InlineData(1, 2, 0, false)]
    [InlineData(1, 1, 1, false)]
    [InlineData(1, 1, 1, true)]
    [InlineData(2, 0, 1, true)]
    [InlineData(2, 1, 0, false)]
    [InlineData(2, 1, 0, true)]
    public async Task NoOrderOfReports_LeavesTheSetStuck(int centrals, int calls, int repeats, bool autoRestart)
    {
        var failures = new ConcurrentBag<string>();
        var options = new ParallelOptions { CancellationToken = Token, MaxDegreeOfParallelism = 4 };

        await Parallel.ForEachAsync(Orders.Of(centrals, calls, repeats, autoRestart), options, async (order, _) =>
        {
            Simulation run = await Simulation.RunAsync(order, autoRestart);
            if (!run.IsPossible)
                return;
            if (!run.IsRightAfterwards || !(run.IsRight || run.IsAmbiguous))
                failures.Add(order);
        });

        failures.ShouldBeEmpty();
    }

    /// <summary> The orders after which the set is judged wrongly, one for each reason </summary>
    [Theory]
    // The link and the end came after the next start, as they would for a central that connected since
    [InlineData("C0 change( | ) L0 E0")]
    [InlineData("C0 change( | ) E0 L0")]
    // A repeated end, and a link that was reported only after the next start
    [InlineData("C0 L0 E0 D0 start( ) C1 E1 change( | ) L1 R0")]
    [InlineData("C0 E0 stop( ) start( ) R0 L0")]
    public async Task AnOrderThatLooksLikeAnotherOne_IsRightAgainAfterTheNextStart(string order)
    {
        Simulation run = await Simulation.RunAsync(order, autoRestart: false);

        run.IsPossible.ShouldBeTrue();
        run.IsAmbiguous.ShouldBeTrue();
        run.IsRight.ShouldBeFalse();
        run.IsRightAfterwards.ShouldBeTrue();
    }

    /// <summary> Lists the orders </summary>
    private static class Orders
    {
        private static readonly string[][] Calls =
        [
            ["start(", ")"],
            ["stop(", ")"],
            ["change(", "|", ")"],
        ];

        public static IEnumerable<string> Of(int centrals, int calls, int repeats, bool autoRestart)
        {
            return From([], [], [.. Enumerable.Repeat("", centrals)], next: 0, calls, repeats, canConnect: true);

            // The call holds the marks that are left of the one under way; the reports the ones each central has
            IEnumerable<string> From(
                string[] order,
                string[] call,
                string[] reports,
                int next,
                int callsLeft,
                int repeatsLeft,
                bool canConnect
            )
            {
                if (
                    call is []
                    && callsLeft is 0
                    && next == centrals
                    && reports.All(r => r.Contains('L') && r.Contains('E'))
                )
                    yield return string.Join(' ', order);
                IEnumerable<string>[] following =
                [
                    .. call is [var mark, .. string[] marks]
                        ? [From([.. order, mark], marks, reports, next, callsLeft, repeatsLeft, marks is [])]
                    : callsLeft is 0 ? []
                    : Calls.Select(started =>
                        From([.. order, started[0]], started[1..], reports, next, callsLeft - 1, repeatsLeft, false)
                    ),
                    // Whenever the central connects during a run makes no difference, so only at the start of the run
                    .. canConnect && next < centrals
                        ? [From([.. order, $"C{next}"], call, reports, next + 1, callsLeft, repeatsLeft, false)]
                        : Array.Empty<IEnumerable<string>>(),
                    .. from central in Enumerable.Range(0, next)
                    from report in "LED"
                    where !reports[central].Contains(report)
                    where report is not 'D' || reports[central].Contains('L')
                    where report is not 'L' || central is 0 || reports[central - 1].Contains('L')
                    let reported = reports[central] + report
                    select From(
                        [.. order, $"{report}{central}"],
                        call,
                        [.. reports[..central], reported, .. reports[(central + 1)..]],
                        next,
                        callsLeft,
                        repeatsLeft,
                        autoRestart && call is [] && reported.Length is 3
                    ),
                    .. from central in Enumerable.Range(0, repeatsLeft is 0 ? 0 : next)
                    where reports[central].Contains('E')
                    select From([.. order, $"R{central}"], call, reports, next, callsLeft, repeatsLeft - 1, false),
                ];
                foreach (string found in following.SelectMany(orders => orders))
                    yield return found;
            }
        }
    }

    /// <summary> A controller that reports in the given order, and what became of the set </summary>
    private sealed class Simulation
    {
        private readonly Lock _lock = new();
        private readonly FakeController _controller;
        private readonly AdvertisingSet _set;
        private readonly bool _autoRestart;

        // The reports that come before each of the next answers
        private readonly Queue<string[]> _beforeAnswers = [];
        private readonly Dictionary<char, Central> _centrals = [];
        private bool _isOnAir = true;
        private bool _wasStartedOnAir;
        private bool _hasLateCentral;
        private bool _hasRepeatedEnd;
        private bool _hasLinkAfterAnotherStart;
        private int _starts;

        private Simulation(FakeController controller, AdvertisingSet set, bool autoRestart)
        {
            _controller = controller;
            _set = set;
            _autoRestart = autoRestart;
            controller.Answer(FakeAdvertisingSets.Enable, OnEnable);
        }

        /// <summary> Whether every central connected while the set was on air </summary>
        public bool IsPossible { get; private set; } = true;

        /// <summary> Whether the host cannot know which run ended: a central was reported only after the next start, or its link was and an end was repeated </summary>
        public bool IsAmbiguous => _hasLateCentral || (_hasRepeatedEnd && _hasLinkAfterAnotherStart);

        /// <summary> Whether the next start found the set as the controller had it </summary>
        public bool IsRight { get; private set; }

        /// <summary> The same for the starts after the next two centrals </summary>
        public bool IsRightAfterwards { get; private set; }

        public static async Task<Simulation> RunAsync(string order, bool autoRestart)
        {
            await using var controller = new FakeController();
            await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
            await using AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
                Data,
                TimeSpan.FromSeconds(1),
                BleEventType.AdvInd,
                autoRestart: autoRestart,
                cancellationToken: Token
            );
            var simulation = new Simulation(controller, set, autoRestart);
            await simulation.RunAsync(order.Split(' '));
            simulation.IsRight = await simulation.StartsRightAsync();
            await simulation.RunAsync(["C8", "E8", "L8", "D8"]);
            bool isRightAfterOne = await simulation.StartsRightAsync();
            await simulation.RunAsync(["C9", "L9", "E9", "D9"]);
            simulation.IsRightAfterwards = isRightAfterOne && await simulation.StartsRightAsync();
            return simulation;
        }

        /// <summary> A set that counts as advertising is not started, and one that counts as stopped is </summary>
        private async Task<bool> StartsRightAsync()
        {
            lock (_lock)
                _wasStartedOnAir = false;
            await _set.StartAsync(Token);
            lock (_lock)
                return _isOnAir && !_wasStartedOnAir;
        }

        private async Task RunAsync(string[] steps)
        {
            for (var i = 0; i < steps.Length; i++)
            {
                if (steps[i][^1] is not '(')
                {
                    await PushAsync(steps[i]);
                    continue;
                }
                string call = steps[i];
                int end = Array.IndexOf(steps, ")", i);
                string[][] reports =
                [
                    .. string.Join(' ', steps[(i + 1)..end])
                        .Split('|')
                        .Select(slot => slot.Split(' ', StringSplitOptions.RemoveEmptyEntries)),
                ];
                lock (_lock)
                {
                    foreach (string[] slot in reports)
                        _beforeAnswers.Enqueue(slot);
                }
                await (
                    call switch
                    {
                        "start(" => _set.StartAsync(Token),
                        "stop(" => _set.StopAsync(Token),
                        _ => _set.SetAdvertisingParametersAndRestartAsync(_set.Parameters, Token),
                    }
                );
                // The set had nothing to send, so no answer took the reports along
                string[] left;
                lock (_lock)
                {
                    left = [.. _beforeAnswers.SelectMany(slot => slot)];
                    _beforeAnswers.Clear();
                }
                foreach (string report in left)
                    await PushAsync(report);
                i = end;
            }
        }

        private async Task PushAsync(string step)
        {
            HciMessage? message;
            lock (_lock)
                message = Take(step);
            if (message is null)
                return;
            await _controller.PushAsync(message);
            if (!_autoRestart)
                return;
            // Gives the restart, which nothing announces, the time to happen
            for (var i = 0; i < 10 && _centrals.Values.All(central => central.IsGone); i++)
            {
                lock (_lock)
                {
                    if (_isOnAir)
                        return;
                }
                await Task.Delay(1, Token);
            }
        }

        private IEnumerable<HciMessage> OnEnable(HciMessage command)
        {
            lock (_lock)
            {
                HciMessage[] reports = _beforeAnswers.TryDequeue(out string[]? steps)
                    ? [.. steps.Select(Take).OfType<HciMessage>()]
                    : [];
                bool isStart = command.PduBytes[3] is 0x01;
                if (isStart)
                {
                    _wasStartedOnAir |= _isOnAir;
                    _starts++;
                }
                _isOnAir = isStart;
                return [.. reports, RecordedEnables.Accepted];
            }
        }

        /// <summary> Does what happens in a step </summary>
        /// <returns> What the controller reports of it </returns>
        private HciMessage? Take(string step)
        {
            if (step[0] is 'C')
            {
                IsPossible &= _isOnAir || step[1] is '8' or '9';
                if (_isOnAir)
                    _centrals[step[1]] = new Central(_starts);
                _isOnAir = false;
                return null;
            }
            if (!_centrals.TryGetValue(step[1], out Central? central))
                return null;
            if (central.Handle is 0)
            {
                // The lowest one that is free, as controllers choose it
                central.Handle = Enumerable
                    .Range(1, _centrals.Count)
                    .Select(handle => (ushort)handle)
                    .First(handle => _centrals.Values.All(other => other.Handle != handle || other.IsGone));
                _hasLateCentral |= central.Run != _starts;
            }
            switch (step[0])
            {
                case 'L':
                    _hasLinkAfterAnotherStart |= central.Run != _starts;
                    return HciAdapter.ConnectionComplete(central.Handle, role: HciLeConnectionRole.Peripheral);
                case 'D':
                    central.IsGone = true;
                    return HciMessages.HciDisconnectionCompleteEvent(
                        central.Handle,
                        HciCommandStatus.RemoteUserTerminatedConnection
                    );
                case 'E':
                    // The same bytes as the end of an earlier central with this handle, so that one counts as reported first
                    IsPossible &= _centrals.Values.All(other =>
                        other == central || other.Handle != central.Handle || other.HasEnd || other.Run > central.Run
                    );
                    central.HasEnd = true;
                    break;
                default:
                    _hasRepeatedEnd = true;
                    break;
            }
            return HciAdapter.SetTerminated(advertisingHandle: 0, central.Handle);
        }

        /// <summary> A central that connected through the given run </summary>
        private sealed class Central(int run)
        {
            public int Run { get; } = run;
            public ushort Handle { get; set; }
            public bool HasEnd { get; set; }
            public bool IsGone { get; set; }
        }
    }
}
