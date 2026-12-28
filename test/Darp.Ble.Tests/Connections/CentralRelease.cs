using Darp.Ble.Connections;

namespace Darp.Ble.Tests.Connections;

/// <summary> Tells a test when a central is over for good, as the app can see it </summary>
internal static class CentralRelease
{
    /// <summary> Watches a central that is connected </summary>
    /// <returns> Completes once its connection ended, its handlers returned and its states are disposed </returns>
    public static Task WatchRelease(this ConnectedCentral central) =>
        central.GetOrAddState(() => new ReleaseState()).Released;

    private sealed class ReleaseState : IDisposable
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Released => _released.Task;

        public void Dispose() => _released.TrySetResult();
    }
}
