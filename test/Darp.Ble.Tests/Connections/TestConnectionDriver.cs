using System.Threading.Channels;
using Darp.Ble.Backends;
using Darp.Ble.Connections;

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

    /// <summary> How many operations the core handed over </summary>
    public int HandedOverCount { get; private set; }

    public int DisposeCount { get; private set; }

    /// <summary> When set, disposal waits until the test completes it </summary>
    public TaskCompletionSource? HoldDispose { get; set; }

    public int DisconnectCount { get; private set; }

    /// <summary> When set, taking the link down ends the running operations, then waits until the test completes it </summary>
    public TaskCompletionSource? HoldDisconnect { get; set; }

    /// <summary> How many disconnects fail because the link cannot be taken down; the ones after them succeed </summary>
    public int FailingDisconnects { get; set; }

    /// <summary> When set, a discovery that fails tells the driver that the link is lost, which it reports before the discovery ends </summary>
    public DisconnectInfo? LostLinkOfFailedDiscovery { get; set; }

    /// <summary> Runs when the core hands an operation over, while its call to the driver still runs </summary>
    public Action<PendingRequest>? OnHandOver { get; set; }

    /// <summary> Waits for the next operation the core hands over </summary>
    public ValueTask<PendingRequest> NextRequestAsync(CancellationToken cancellationToken) =>
        _handedOver.Reader.ReadAsync(cancellationToken);

    public Task<int> ExchangeMtuAsync(int clientMtu, GattRequest request) => Task.FromResult(Math.Min(clientMtu, 247));

    public async Task<IReadOnlyList<IRemoteServiceDriver>> DiscoverServicesAsync(GattRequest request)
    {
        PendingRequest pending = HandOver("discovery", request);
        try
        {
            return (IReadOnlyList<IRemoteServiceDriver>?)await pending.Done.ConfigureAwait(false) ?? [];
        }
        catch (Exception) when (LostLinkOfFailedDiscovery is { } info)
        {
            // The core may dispose this driver right away; the discovery keeps the failure it already has
            Sink.OnDisconnected(info);
            throw;
        }
    }

    /// <summary> Records a request the core handed over </summary>
    public PendingRequest HandOver(string kind, GattRequest request) => Record(new PendingRequest(this, kind, request));

    /// <summary> Records a write without response the core handed over </summary>
    public PendingRequest HandOverCommand() => Record(new PendingRequest(this, "command", request: null));

    private PendingRequest Record(PendingRequest pending)
    {
        lock (_running)
        {
            HandedOverCount++;
            _running.Add(pending);
        }
        _handedOver.Writer.TryWrite(pending);
        OnHandOver?.Invoke(pending);
        return pending;
    }

    public async Task DisconnectAsync()
    {
        bool fails = DisconnectCount < FailingDisconnects;
        DisconnectCount++;
        FailRunning();
        if (HoldDisconnect is not null)
            await HoldDisconnect.Task.ConfigureAwait(false);
        if (fails)
            throw new IOException("The link stays up");
    }

    public async ValueTask DisposeAsync()
    {
        DisposeCount++;
        FailRunning();
        if (HoldDispose is not null)
            await HoldDispose.Task.ConfigureAwait(false);
    }

    /// <summary> Whether what runs goes on when the link ends, like a call into the operating system </summary>
    public bool KeepsRunning { get; set; }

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
