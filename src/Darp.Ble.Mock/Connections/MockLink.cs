using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Mock.Gatt;

namespace Darp.Ble.Mock.Connections;

/// <summary>
/// One connection between two mock adapters. It goes down once: when one side ends it, the other side learns it as a
/// remote disconnect; when it is lost, both sides learn why
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The semaphore has no wait handle, so there is nothing to dispose"
)]
internal sealed class MockLink
{
    // The longest value of an attribute; a read over the air ends there too
    private const int MaxValueLength = 512;

    private readonly IConnectionSink _centralSink;
    private readonly IGattServerSink _peripheralSink;
    private readonly Lock _lock = new();
    private readonly Dictionary<GattServiceDefinition, MockRemoteService> _services = [];
    private readonly Dictionary<GattCharacteristicDefinition, MockRemoteCharacteristic> _characteristics = [];
    private readonly Dictionary<GattDescriptorDefinition, MockRemoteDescriptor> _descriptors = [];
    private readonly HashSet<GattCharacteristicDefinition> _subscribed = [];

    // Fails the central's request that waits for the peripheral's answer; one at a time, as the core holds the ATT slot
    // until it ends. The link going down fails it at once
    private Action? _failOutstanding;
    private bool _down;

    // What the central sends arrives one after another: the core may call for a request and a write without response at once.
    // Without a maximum of 1, because the end of the link gives one turn more, for whoever waits
    private readonly SemaphoreSlim _arrival = new(1);

    private readonly TaskCompletionSource _setStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MockLink(
        MockCentralDriver central,
        IConnectionSink centralSink,
        MockPeripheralDriver peripheral,
        IGattServerSink peripheralSink
    )
    {
        CentralDriver = central;
        PeripheralDriver = peripheral;
        _centralSink = centralSink;
        _peripheralSink = peripheralSink;
        Central = new MockConnectionDriver(this);
        GapService = new MockGapService(peripheral);
        GattService = peripheral.IncludeGattService ? new MockGattService(this) : null;
        Peripheral = new MockCentralConnection(this, central.Address);
    }

    public MockCentralDriver CentralDriver { get; }

    /// <summary> The peripheral role the central connected to </summary>
    public MockPeripheralDriver PeripheralDriver { get; }

    /// <summary> The GAP service the peripheral serves itself </summary>
    public MockGapService GapService { get; }

    /// <summary> The GATT service the peripheral serves itself, or null for one without it </summary>
    public MockGattService? GattService { get; }

    /// <summary> Whether the link went down </summary>
    public bool IsDown
    {
        get
        {
            lock (_lock)
                return _down;
        }
    }

    /// <summary>
    /// Completes once the advertising set the central came through reported that it stopped. The peripheral knows the central
    /// before that, and must not end the link earlier: the set would take itself for advertising and not start again
    /// </summary>
    public Task SetStopped => _setStopped.Task;

    /// <summary> The set reported that it stopped </summary>
    public void OnSetStopped() => _setStopped.TrySetResult();

    /// <summary> The central's side </summary>
    public MockConnectionDriver Central { get; }

    /// <summary> The peripheral's side </summary>
    public MockCentralConnection Peripheral { get; }

    /// <summary> The central's object for a service; the same one on every discovery, which the core runs one at a time </summary>
    public MockRemoteService GetService(GattServiceDefinition definition)
    {
        if (!_services.TryGetValue(definition, out MockRemoteService? service))
        {
            service = new MockRemoteService(this, definition);
            _services.Add(definition, service);
        }
        return service;
    }

    /// <summary> The central's object for a characteristic; the same one on every discovery </summary>
    public MockRemoteCharacteristic GetCharacteristic(GattCharacteristicDefinition definition)
    {
        lock (_lock)
        {
            if (!_characteristics.TryGetValue(definition, out MockRemoteCharacteristic? characteristic))
            {
                characteristic = new MockRemoteCharacteristic(this, definition);
                _characteristics.Add(definition, characteristic);
            }
            return characteristic;
        }
    }

    /// <summary> The central's object for a descriptor; the same one on every discovery, which the core runs one at a time </summary>
    public MockRemoteDescriptor GetDescriptor(GattDescriptorDefinition definition)
    {
        if (!_descriptors.TryGetValue(definition, out MockRemoteDescriptor? descriptor))
        {
            descriptor = new MockRemoteDescriptor(this, definition);
            _descriptors.Add(definition, descriptor);
        }
        return descriptor;
    }

    /// <summary> The MTU of the link: the default until the central's exchange </summary>
    public int Mtu { get; set; } = 23;

    /// <summary> The central reads; the peripheral's handler answers </summary>
    public Task<byte[]> ReadAsync(GattAttributeDefinition characteristic, GattRequest request) =>
        RunAsync(request, async () =>
        {
            byte[] value = await _peripheralSink.OnReadRequest(Peripheral, characteristic).ConfigureAwait(false);
            // A transport copies what it sends; the central never shares the peripheral's buffer
            return value.AsSpan(0, Math.Min(value.Length, MaxValueLength)).ToArray();
        });

    /// <summary> The central writes with a write request; the peripheral's handler answers </summary>
    public Task WriteAsync(GattAttributeDefinition characteristic, ReadOnlyMemory<byte> value, GattRequest request) =>
        RunAsync<object?>(request, async () =>
        {
            await _peripheralSink.OnWriteRequest(Peripheral, characteristic, value).ConfigureAwait(false);
            return null;
        });

    /// <summary> The central writes with a write command; the peripheral's handler runs on its own, its answer is dropped </summary>
    public async ValueTask WriteWithoutResponseAsync(
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken,
        CancellationToken connectionClosed
    )
    {
        using Turn turn = await WaitForArrivalAsync(cancellationToken, connectionClosed).ConfigureAwait(false);
        // The core copies the value before the handler runs, so the caller's buffer is free once this returns
        _peripheralSink.OnWriteCommand(Peripheral, characteristic, value);
    }

    /// <summary> The central writes the CCCD of a characteristic </summary>
    public async Task SetSubscribedAsync(GattCharacteristicDefinition characteristic, bool enabled, GattRequest request)
    {
        using Turn turn = await WaitForArrivalAsync(request.HandOffToken).ConfigureAwait(false);
        request.OnTransactionSent();
        try
        {
            SetSubscribed(characteristic, enabled);
        }
        finally
        {
            request.OnTransactionAnswered();
        }
    }

    private void SetSubscribed(GattCharacteristicDefinition characteristic, bool enabled)
    {
        lock (_lock)
        {
            if (_down)
                throw new IOException("The mock link is down");
            if (enabled)
                _subscribed.Add(characteristic);
            else
                _subscribed.Remove(characteristic);
        }
        // As a peripheral's stack does when a CCCD is written
        _peripheralSink.OnSubscriptionChanged(Peripheral, characteristic, enabled);
    }

    /// <summary> The peripheral notifies; the central gets it while it subscribed, as a peripheral's stack decides </summary>
    public void Notify(
        GattCharacteristicDefinition characteristic,
        ReadOnlySpan<byte> value,
        CancellationToken cancellationToken
    )
    {
        lock (_lock)
        {
            // With the subscription: one that is on again must not get a value from before it was off
            cancellationToken.ThrowIfCancellationRequested();
            if (_down)
                throw new IOException("The mock link is down");
            if (!_subscribed.Contains(characteristic))
                return;
        }
        _centralSink.OnNotification(GetCharacteristic(characteristic), value);
    }

    public void DisconnectFromCentral()
    {
        if (!TakeDown())
            return;
        _peripheralSink.OnCentralDisconnected(Peripheral, new DisconnectInfo(DisconnectReason.RemoteRequest));
        FailRunning();
    }

    public void DisconnectFromPeripheral()
    {
        if (!TakeDown())
            return;
        // A driver reports the disconnect before it fails what still runs
        _centralSink.OnDisconnected(new DisconnectInfo(DisconnectReason.RemoteRequest));
        FailRunning();
    }

    /// <summary> The link is lost without either side ending it, e.g. as a device leaves range: both sides learn the reason </summary>
    public void Lose(DisconnectReason reason)
    {
        if (!TakeDown())
            return;
        var info = new DisconnectInfo(reason);
        _centralSink.OnDisconnected(info);
        _peripheralSink.OnCentralDisconnected(Peripheral, info);
        FailRunning();
    }

    /// <summary> Waits until what arrived before is with the peripheral; nothing arrives when it throws </summary>
    /// <param name="cancellationToken"> Ends the wait; the one of a request is also cancelled when the central closes the connection </param>
    /// <param name="connectionClosed"> For a write without response: the central closes the connection, a moment before the link is down </param>
    /// <returns> The turn; the next one arrives once it is disposed </returns>
    private async ValueTask<Turn> WaitForArrivalAsync(
        CancellationToken cancellationToken,
        CancellationToken connectionClosed = default
    )
    {
        await _arrival.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!cancellationToken.IsCancellationRequested && !connectionClosed.IsCancellationRequested && !IsDown)
            return new Turn(_arrival);
        _arrival.Release();
        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException("The mock link is down");
    }

    /// <summary> Runs a request of the central; the next one arrives once the peripheral has it, not once it answered </summary>
    private async Task<T> RunAsync<T>(GattRequest request, Func<Task<T>> answer)
    {
        Task<T> running;
        using (await WaitForArrivalAsync(request.HandOffToken).ConfigureAwait(false))
            running = CarryAsync(answer);
        request.OnTransactionSent();
        try
        {
            return await running.ConfigureAwait(false);
        }
        finally
        {
            request.OnTransactionAnswered();
        }
    }

    /// <summary> Carries a request to the peripheral; its answer, or the link going down, ends it </summary>
    private Task<T> CarryAsync<T>(Func<Task<T>> answer)
    {
        var outstanding = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action fail = () => outstanding.TrySetException(new IOException("The mock link is down"));
        lock (_lock)
        {
            if (_down)
                throw new IOException("The mock link is down");
            _failOutstanding = fail;
        }
        // The peripheral's handler may take longer than the link lives; its result is observed either way
        _ = answer()
            .ContinueWith(
                task =>
                {
                    // The peripheral's connection ends: no answer comes, the link going down ends the request
                    if (task.IsCanceled)
                        return;
                    lock (_lock)
                    {
                        if (_failOutstanding == fail)
                            _failOutstanding = null;
                    }
                    outstanding.TrySetFromTask(task);
                },
                TaskScheduler.Default
            );
        return outstanding.Task;
    }

    /// <summary> The link goes down; false when it was down already. <see cref="FailRunning"/> follows once the core knows </summary>
    private bool TakeDown()
    {
        lock (_lock)
        {
            if (_down)
                return false;
            _down = true;
            return true;
        }
    }

    /// <summary> Fails the request that waits for its answer, and frees whoever waits to arrive </summary>
    private void FailRunning()
    {
        Action? failOutstanding;
        lock (_lock)
            failOutstanding = _failOutstanding;
        failOutstanding?.Invoke();
        _arrival.Release();
    }

    /// <summary> What the central sends arrives while it holds this; disposed once </summary>
    private readonly struct Turn(SemaphoreSlim arrival) : IDisposable
    {
        private readonly SemaphoreSlim _arrival = arrival;

        public void Dispose() => _arrival.Release();
    }
}
