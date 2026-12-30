using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Data.AssignedNumbers;

namespace Darp.Ble.Tests.Connections;

/// <summary> A peripheral role the test drives: it connects centrals and decides when each notification is accepted </summary>
internal sealed class TestPeripheralDriver : IPeripheralDriver
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ICentralConnectionDriver, TaskCompletionSource> _holds = [];
    private IGattServerSink? _sink;
    private GattServiceDefinition? _added;

    public IGattServerSink Sink => _sink ?? throw new InvalidOperationException("Not attached");

    /// <summary> Notifications the backend accepted, in order, with the central they went to </summary>
    public List<(BleAddress Central, byte[] Value)> Accepted { get; } = [];

    /// <summary> Centrals whose notifications fail </summary>
    public HashSet<ICentralConnectionDriver> Failing { get; } = [];

    /// <summary> The one characteristic of the added service </summary>
    public GattCharacteristicDefinition AddedCharacteristic =>
        _added?.Characteristics.Single() ?? throw new InvalidOperationException("Nothing added");

    public void Attach(IGattServerSink sink) => _sink = sink;

    public Task AddServiceAsync(GattServiceDefinition service, CancellationToken cancellationToken)
    {
        _added = service;
        return Task.CompletedTask;
    }

    public TestCentralConnection Connect(byte address)
    {
        var central = new TestCentralConnection(this, new BleAddress(BleAddressType.Public, (UInt48)address));
        Sink.OnCentralConnected(central);
        return central;
    }

    /// <summary> Connects a central and turns its notifications of the added characteristic on </summary>
    public TestCentralConnection ConnectSubscribed(byte address)
    {
        TestCentralConnection central = Connect(address);
        Sink.OnSubscriptionChanged(central, AddedCharacteristic, enabled: true);
        return central;
    }

    /// <summary> The central ends its link </summary>
    public void Leave(TestCentralConnection central) =>
        Sink.OnCentralDisconnected(central, new DisconnectInfo(DisconnectReason.RemoteRequest));

    /// <summary> Holds the notifications of a central until the test releases them </summary>
    public TaskCompletionSource Hold(ICentralConnectionDriver central)
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
            _holds[central] = hold;
        return hold;
    }

    public async ValueTask NotifyAsync(
        ICentralConnectionDriver central,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        TaskCompletionSource? hold;
        lock (_lock)
            _holds.TryGetValue(central, out hold);
        // Waiting for buffer space honours the token
        if (hold is not null)
            await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (Failing.Contains(central))
            throw new IOException("The central's link failed");
        lock (_lock)
            Accepted.Add((central.Address, value.ToArray()));
    }

    public void SetGapIdentity(string deviceName, AppearanceValues appearance) { }

    public Task DisconnectAsync(ICentralConnectionDriver central)
    {
        Sink.OnCentralDisconnected(central, new DisconnectInfo(DisconnectReason.LocalRequest));
        return Task.CompletedTask;
    }
}
