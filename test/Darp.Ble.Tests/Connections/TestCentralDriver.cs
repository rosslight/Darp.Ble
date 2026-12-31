using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;

namespace Darp.Ble.Tests.Connections;

/// <summary> Connects to every address, at once unless the test holds it; the test drives the connection through <see cref="Connection"/> </summary>
internal sealed class TestCentralDriver : ICentralDriver
{
    private readonly TaskCompletionSource<TestConnectionDriver> _connected = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary> When set, connecting waits until the test completes it </summary>
    public TaskCompletionSource? HoldConnect { get; init; }

    /// <summary> Completes when a connect reached the driver </summary>
    public TaskCompletionSource Connecting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary> The connection opened first </summary>
    public Task<TestConnectionDriver> Connection => _connected.Task;

    public async Task<IConnectionDriver> ConnectAsync(
        BleAddress address,
        BleConnectionParameters parameters,
        IConnectionSink sink,
        CancellationToken cancellationToken
    )
    {
        Connecting.TrySetResult();
        if (HoldConnect is not null)
            await HoldConnect.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        var connection = new TestConnectionDriver(sink);
        _connected.TrySetResult(connection);
        return connection;
    }
}
