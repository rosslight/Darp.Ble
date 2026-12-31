using System.Threading.Channels;
using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Darp.Ble.HciHost.Tests.Scenarios;

/// <summary> The peripheral as a simulated peripheral of the Mock backend </summary>
internal sealed class MockPeer : IScenarioPeer
{
    private readonly MockHost _mock;
    private readonly State _state;

    private MockPeer(
        MockHost mock,
        State state,
        ConnectedPeripheral connection,
        RemoteGattCharacteristic characteristic
    )
    {
        _mock = mock;
        _state = state;
        Connection = connection;
        Characteristic = characteristic;
    }

    public static async Task<IScenarioPeer> ConnectAsync()
    {
        var state = new State();
        MockHost mock = await MockHost.OpenAsync(service =>
            state.Hosted = service.AddCharacteristic(
                0xFF01,
                GattProperty.Read | GattProperty.Write | GattProperty.Notify,
                onRead: async (_, cancellationToken) =>
                {
                    await state.OnRequestAsync("read", cancellationToken);
                    return state.Value;
                },
                onWrite: async (_, value, cancellationToken) =>
                {
                    await state.OnRequestAsync($"write {Convert.ToHexString(value.Span)}", cancellationToken);
                    return GattProtocolStatus.Success;
                }
            )
        );
        ConnectedPeripheral connection = await mock.ConnectAsync();
        RemoteGattCharacteristic characteristic = (await MockHost.DiscoverAsync(connection))[0];
        return new MockPeer(mock, state, connection, characteristic);
    }

    public FakeTimeProvider Time => _mock.Time;

    public ConnectedPeripheral Connection { get; }

    public RemoteGattCharacteristic Characteristic { get; }

    public bool HoldAnswers
    {
        get => _state.Hold;
        set => _state.Hold = value;
    }

    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (_state)
                return [.. _state.Traffic.Where(entry => entry is not Answer)];
        }
    }

    public IReadOnlyList<string> Traffic
    {
        get
        {
            lock (_state)
                return [.. _state.Traffic];
        }
    }

    public Task WaitForRequestsAsync(int count) => WaitForAsync(count).WithWatchdog($"{count} requests");

    private async Task WaitForAsync(int count)
    {
        while (Requests.Count < count)
            await _state.Changed.Reader.ReadAsync(TestContext.Current.CancellationToken);
    }

    public Task ReleaseAnswerAsync()
    {
        TaskCompletionSource held;
        lock (_state)
        {
            held = _state.Held.Dequeue();
            _state.Traffic.Add(Answer);
        }
        held.SetResult();
        return Task.CompletedTask;
    }

    public void SetValue(byte[] value) => _state.Value = value;

    public async Task NotifyAsync(byte[] value)
    {
        if (_state.Hosted is { } hosted)
        {
            ConnectedCentral central = _mock.Host.Peripheral.ConnectedCentrals.Single();
            await hosted.NotifyAsync(central, value, TestContext.Current.CancellationToken);
        }
    }

    public Task DisconnectAsync() =>
        _mock.Host.Peripheral.ConnectedCentrals.Single().DisconnectAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => _mock.DisposeAsync();

    private const string Answer = "answer";

    private sealed class State
    {
        public LocalGattCharacteristic? Hosted { get; set; }
        public bool Hold { get; set; }
        public byte[] Value { get; set; } = [0];
        public List<string> Traffic { get; } = [];
        public Queue<TaskCompletionSource> Held { get; } = new();
        public Channel<bool> Changed { get; } = Channel.CreateUnbounded<bool>();

        /// <summary> Records the request; a held answer waits for its release or for the end of the connection </summary>
        public Task OnRequestAsync(string request, CancellationToken cancellationToken)
        {
            Task answer = Task.CompletedTask;
            lock (this)
            {
                Traffic.Add(request);
                if (Hold)
                {
                    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Held.Enqueue(held);
                    answer = held.Task.WaitAsync(cancellationToken);
                }
                else
                {
                    Traffic.Add(Answer);
                }
            }
            Changed.Writer.TryWrite(true);
            return answer;
        }
    }
}
