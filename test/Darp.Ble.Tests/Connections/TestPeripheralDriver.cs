using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;

namespace Darp.Ble.Tests.Connections;

/// <summary> A peripheral role the test drives: it connects centrals and decides when each notification is accepted </summary>
internal sealed class TestPeripheralDriver : IPeripheralDriver
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ICentralConnectionDriver, TaskCompletionSource> _holds = [];
    private IGattServerSink? _sink;

    public IGattServerSink Sink => _sink ?? throw new InvalidOperationException("Not attached");

    /// <summary> Notifications the backend accepted, in order, with the central they went to </summary>
    public List<(BleAddress Central, byte[] Value)> Accepted { get; } = [];

    /// <summary> Centrals whose notifications fail </summary>
    public HashSet<ICentralConnectionDriver> Failing { get; } = [];

    public GattServiceDefinition? Added { get; private set; }

    /// <summary> The driver calls the core made, in order </summary>
    public List<string> Calls { get; } = [];

    public void Attach(IGattServerSink sink)
    {
        Calls.Add("attach");
        _sink = sink;
    }

    public Task AddServiceAsync(GattServiceDefinition service, CancellationToken cancellationToken)
    {
        Added = service;
        return Task.CompletedTask;
    }

    /// <summary> Connects a central and turns its notifications of the added characteristic on </summary>
    public TestCentralConnection ConnectSubscribed(byte address)
    {
        var central = new TestCentralConnection(new BleAddress(BleAddressType.Public, (UInt48)address));
        Sink.OnCentralConnected(central);
        Sink.OnSubscriptionChanged(central, AddedCharacteristic, enabled: true);
        return central;
    }

    public GattCharacteristicDefinition AddedCharacteristic =>
        Added?.Characteristics.Single() ?? throw new InvalidOperationException("Nothing added");

    /// <summary> Holds the notifications of a central until the test releases them </summary>
    public TaskCompletionSource Hold(ICentralConnectionDriver central)
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
            _holds[central] = hold;
        return hold;
    }

    /// <summary> Whether a held notification goes on when it is cancelled, like a call into the operating system </summary>
    public bool IgnoresCancellation { get; init; }

    /// <summary> Runs when the core hands a notification over, before anything else happens to it </summary>
    public Action<ICentralConnectionDriver, CancellationToken>? OnNotify { get; set; }

    public async ValueTask NotifyAsync(
        ICentralConnectionDriver central,
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        OnNotify?.Invoke(central, cancellationToken);
        TaskCompletionSource? hold;
        lock (_lock)
            _holds.TryGetValue(central, out hold);
        // Waiting for buffer space honours the token
        if (hold is not null)
            await hold
                .Task.WaitAsync(IgnoresCancellation ? CancellationToken.None : cancellationToken)
                .ConfigureAwait(false);
        if (Failing.Contains(central))
            throw new IOException("The central's link failed");
        lock (_lock)
            Accepted.Add((central.Address, value.ToArray()));
    }

    public void SetGapIdentity(string deviceName, Darp.Ble.Data.AssignedNumbers.AppearanceValues appearance) =>
        Calls.Add($"identity {deviceName}");

    /// <summary> When set, taking a link down waits until the test completes it </summary>
    public TaskCompletionSource? HoldDisconnect { get; set; }

    /// <summary> How many disconnects fail because the link cannot be taken down; the ones after them succeed </summary>
    public int FailingDisconnects { get; set; }

    public int DisconnectCount { get; private set; }

    public async Task DisconnectAsync(ICentralConnectionDriver central, CancellationToken cancellationToken)
    {
        bool fails = DisconnectCount < FailingDisconnects;
        DisconnectCount++;
        if (HoldDisconnect is not null)
            await HoldDisconnect.Task.ConfigureAwait(false);
        if (fails)
            throw new IOException("The link stays up");
        Sink.OnCentralDisconnected(central, new DisconnectInfo(DisconnectReason.LocalRequest));
    }
}
