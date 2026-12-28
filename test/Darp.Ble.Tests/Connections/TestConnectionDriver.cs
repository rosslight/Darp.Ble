using System.Threading.Channels;
using Darp.Ble.Backends;
using Darp.Ble.Connections;

namespace Darp.Ble.Tests.Connections;

/// <summary> A connection whose operations wait until the test answers them; the MTU exchange answers at once unless told otherwise </summary>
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

    /// <summary> When set, disposal ends the running operations, then waits until the test completes it </summary>
    public TaskCompletionSource? HoldDispose { get; set; }

    /// <summary> How many disposals fail because the link cannot be taken down; the ones after them succeed </summary>
    public int FailingDisposals { get; set; }

    /// <summary> Whether the peer leaves the MTU exchange unanswered; the test sends it then, and it ends with the driver </summary>
    public bool IsMtuUnanswered { get; init; }

    /// <summary> When set, a discovery that fails tells the driver that the link is lost, which it reports before the discovery ends </summary>
    public DisconnectInfo? LostLinkOfFailedDiscovery { get; set; }

    /// <summary> Runs when the core hands an operation over, while its call to the driver still runs </summary>
    public Action<PendingRequest>? OnHandOver { get; set; }

    /// <summary> Waits for the next operation the core hands over </summary>
    public ValueTask<PendingRequest> NextRequestAsync(CancellationToken cancellationToken) =>
        _handedOver.Reader.ReadAsync(cancellationToken);

    public async Task<int> ExchangeMtuAsync(int clientMtu, GattRequest request)
    {
        if (IsMtuUnanswered)
            await HandOver("mtu", request).Done.ConfigureAwait(false);
        return Math.Min(clientMtu, 247);
    }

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

    /// <summary> Ends every operation still running, as a driver does when its link goes </summary>
    public async ValueTask DisposeAsync()
    {
        PendingRequest[] running;
        bool fails;
        lock (_running)
        {
            fails = DisposeCount < FailingDisposals;
            DisposeCount++;
            running = [.. _running];
        }
        foreach (PendingRequest pending in running)
            pending.Fail(new IOException("The link is down"));
        if (HoldDispose is not null)
            await HoldDispose.Task.ConfigureAwait(false);
        if (fails)
            throw new IOException("The link stays up");
    }
}
