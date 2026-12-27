using System.Collections.Concurrent;
using Darp.Ble.Gap;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Whether each enable command since its creation starts or stops the set, with an answer by its number </summary>
internal sealed class RecordedEnables
{
    public static readonly HciMessage Accepted = HciMessage.CommandCompleteEventToHost("01392000");

    private readonly ConcurrentQueue<bool> _sent = [];

    public RecordedEnables(FakeController controller, Func<int, HciMessage[]> answer)
    {
        controller.Answer(FakeAdvertisingSets.Enable, command =>
        {
            _sent.Enqueue(command.PduBytes[3] is 0x01);
            return answer(_sent.Count);
        });
    }

    public bool[] Sent => [.. _sent];

    /// <summary> Waits for the last command, or for an operation of the set that runs after a restart would have </summary>
    public async Task ShouldEndWithAsync(AdvertisingSet set, bool[] expected)
    {
        await Watchdog.UntilAsync(() => Sent.Length >= expected.Length);
        await set.SetAdvertisingDataAsync(set.Data, TestContext.Current.CancellationToken);
        Sent.ShouldBe(expected);
    }
}
