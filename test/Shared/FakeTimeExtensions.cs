using Microsoft.Extensions.Time.Testing;

namespace Darp.Ble.Testing;

/// <summary> Two ways for the fake clock to move: <see cref="Run"/> for a host that runs, and Advance for one that stands still </summary>
internal static class FakeTimeExtensions
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Lets time pass in small steps, so timers fire on time. A single Advance fires them once and late, as after a pause
    /// of the process
    /// </summary>
    public static void Run(this FakeTimeProvider time, TimeSpan duration)
    {
        DateTimeOffset end = time.GetUtcNow() + duration;
        while (time.GetUtcNow() < end)
        {
            DateTimeOffset now = time.GetUtcNow();
            // Steps end at whole multiples, also after a duration that was none
            TimeSpan step = Step - TimeSpan.FromTicks((now - time.Start).Ticks % Step.Ticks);
            time.Advance(end - now < step ? end - now : step);
        }
    }
}
