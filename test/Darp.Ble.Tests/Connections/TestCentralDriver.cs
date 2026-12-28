using System.Threading.Channels;
using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;

namespace Darp.Ble.Tests.Connections;

/// <summary> Connects at once to every address; the test drives each connection through <see cref="Connection"/> </summary>
internal sealed class TestCentralDriver : ICentralDriver
{
    private readonly TaskCompletionSource<TestConnectionDriver> _connected = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    private readonly Channel<TestConnectionDriver> _opened = Channel.CreateUnbounded<TestConnectionDriver>();

    private int _connectCount;

    /// <summary> When set, connecting waits until the test completes it </summary>
    public TaskCompletionSource? HoldConnect { get; set; }

    /// <summary> Runs when a connect is cancelled, on the thread that cancels it </summary>
    public Action? OnConnectCancelled { get; set; }

    /// <summary> How many disposals of each connection fail </summary>
    public int FailingDisposals { get; init; }

    /// <summary> When set, disposing each connection waits until the test completes it </summary>
    public TaskCompletionSource? HoldDispose { get; init; }

    /// <summary> Runs once the link is up, before the core gets the connection </summary>
    public Action? OnConnected { get; init; }

    /// <summary> When set, a cancelled connect says with it why the attempt could not be taken back </summary>
    public BleException? NotTakenBack { get; init; }

    /// <summary> Completes when a connect reached the driver </summary>
    public TaskCompletionSource Connecting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary> How many connects reached the driver </summary>
    public int ConnectCount => Volatile.Read(ref _connectCount);

    /// <summary> Whether the peer of each connection leaves the MTU exchange unanswered </summary>
    public bool IsMtuUnanswered { get; init; }

    /// <summary> The connection opened first </summary>
    public Task<TestConnectionDriver> Connection => _connected.Task;

    /// <summary> The connections opened, in order </summary>
    public List<TestConnectionDriver> Connections { get; } = [];

    /// <summary> Waits for the next connection </summary>
    public ValueTask<TestConnectionDriver> NextConnectionAsync(CancellationToken cancellationToken) =>
        _opened.Reader.ReadAsync(cancellationToken);

    public async Task<IConnectionDriver> ConnectAsync(
        BleAddress address,
        BleConnectionParameters parameters,
        IConnectionSink sink,
        CancellationToken cancellationToken
    )
    {
        Task held = HoldConnect?.Task.WaitAsync(cancellationToken) ?? Task.CompletedTask;
        // Callbacks run last to first, so this one runs before the wait ends
        await using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            OnConnectCancelled?.Invoke()
        );
        Interlocked.Increment(ref _connectCount);
        Connecting.TrySetResult();
        try
        {
            await held.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (NotTakenBack is not null)
        {
            throw new OperationCanceledException("Not taken back", NotTakenBack, cancellationToken);
        }
        var connection = new TestConnectionDriver(sink)
        {
            FailingDisposals = FailingDisposals,
            HoldDispose = HoldDispose,
            IsMtuUnanswered = IsMtuUnanswered,
        };
        Connections.Add(connection);
        _opened.Writer.TryWrite(connection);
        _connected.TrySetResult(connection);
        OnConnected?.Invoke();
        return connection;
    }
}
