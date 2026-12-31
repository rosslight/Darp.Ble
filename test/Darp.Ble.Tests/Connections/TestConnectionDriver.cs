using System.Threading.Channels;
using Darp.Ble.Backends;
using Darp.Ble.Testing;

namespace Darp.Ble.Tests.Connections;

/// <summary> A connection whose operations wait until the test answers them; the MTU exchange answers at once </summary>
internal sealed class TestConnectionDriver : IConnectionDriver
{
    private readonly Channel<PendingRequest> _handedOver = Channel.CreateUnbounded<PendingRequest>();
    private readonly List<PendingRequest> _running = [];

    public TestConnectionDriver(IConnectionSink sink)
    {
        Sink = sink;
        Characteristic = new TestRemoteCharacteristic(this);
    }

    /// <summary> Reports the connection's events to the core </summary>
    public IConnectionSink Sink { get; }

    /// <summary> The characteristic every discovered service has </summary>
    public TestRemoteCharacteristic Characteristic { get; }

    public int DisconnectCount { get; private set; }

    public int DisposeCount { get; private set; }

    /// <summary> When set, taking the link down waits until the test completes it </summary>
    public TaskCompletionSource? HoldDisconnect { get; set; }

    /// <summary> When set, disposal waits until the test completes it </summary>
    public TaskCompletionSource? HoldDispose { get; set; }

    /// <summary> Whether what runs goes on when the link ends, like a call into the operating system </summary>
    public bool KeepsRunning { get; set; }

    /// <summary> Waits for the next operation the core hands over </summary>
    public Task<PendingRequest> NextRequestAsync() =>
        _handedOver.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WithWatchdog();

    public Task<int> ExchangeMtuAsync(int clientMtu, GattRequest request) => Task.FromResult(Math.Min(clientMtu, 247));

    public async Task<IReadOnlyList<IRemoteServiceDriver>> DiscoverServicesAsync(GattRequest request) =>
        (IReadOnlyList<IRemoteServiceDriver>?)await HandOver("discovery", request).Done.ConfigureAwait(false) ?? [];

    /// <summary> Records an operation the core handed over; a write without response has no request </summary>
    public PendingRequest HandOver(string kind, GattRequest? request)
    {
        var pending = new PendingRequest(kind, request);
        lock (_running)
            _running.Add(pending);
        _handedOver.Writer.TryWrite(pending);
        return pending;
    }

    public async Task DisconnectAsync()
    {
        DisconnectCount++;
        FailRunning();
        if (HoldDisconnect is not null)
            await HoldDisconnect.Task.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        DisposeCount++;
        FailRunning();
        if (HoldDispose is not null)
            await HoldDispose.Task.ConfigureAwait(false);
    }

    /// <summary> Ends everything the test held back </summary>
    public void ReleaseAll()
    {
        KeepsRunning = false;
        FailRunning();
        HoldDisconnect?.TrySetResult();
        HoldDispose?.TrySetResult();
    }

    /// <summary> Ends every operation still running, as a driver does when its link goes </summary>
    private void FailRunning()
    {
        if (KeepsRunning)
            return;
        PendingRequest[] running;
        lock (_running)
            running = [.. _running];
        foreach (PendingRequest pending in running)
            pending.Fail(new IOException("The link is down"));
    }
}
