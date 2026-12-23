using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;
using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Gatt;

namespace Darp.Ble.HciHost.Connections;

/// <summary> The link of a central that connected to this adapter's peripheral role </summary>
internal sealed class HciHostCentralLink : ICentralConnectionDriver, IDisposable
{
    private readonly IGattServerSink _sink;
    private readonly AttributeDatabase _database;
    private readonly AttServer _server;
    private readonly TimeProvider _timeProvider;
    private readonly Action<HciHostCentralLink> _onTransactionTimeout;
    private readonly TaskCompletionSource<DisconnectInfo> _down = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Guards the fields below: the read loop serves the central while the app adds services and notifies
    private readonly Lock _lock = new();

    // The last disconnect of the link
    private Task? _disconnecting;

    // The value of each CCCD for this central; reset with every connection
    private readonly Dictionary<GattCharacteristicDefinition, ushort> _configurations = [];
    private ushort _serviceChangedConfiguration;

    // The request of the central whose answer did not go to the transport yet
    private Transaction? _request;

    // The Service Changed indication waiting for its confirmation
    private Transaction? _indication;

    // Cancelled once one of them took longer than the ATT timeout: ATT failed on the link, so what the server and the app
    // still send, also what waits for a buffer of the controller, is dropped
    private readonly CancellationTokenSource _attFailure = new();
    private readonly CancellationToken _attFailed;

    // Services changed again while an indication was outstanding; indicated once it is confirmed
    private bool _changedWhileIndicating;

    public HciHostCentralLink(
        AclConnection connection,
        BleAddress address,
        AttributeDatabase database,
        IGattServerSink sink,
        TimeProvider timeProvider,
        Action<HciHostCentralLink> onTransactionTimeout
    )
    {
        Connection = connection;
        _attFailed = _attFailure.Token;
        _timeProvider = timeProvider;
        _onTransactionTimeout = onTransactionTimeout;
        Address = address;
        _database = database;
        _sink = sink;
        _server = new AttServer(this, connection, database, sink);
    }

    public BleAddress Address { get; }

    public int Mtu => Connection.AttMtu;

    public AclConnection Connection { get; }

    /// <summary> Whether the core learned of the link; guarded by the peripheral driver </summary>
    public bool IsAnnounced { get; set; }

    /// <summary> Why the link went down before the core learned of it; guarded by the peripheral driver </summary>
    public DisconnectInfo? PendingEnd { get; set; }

    /// <summary> Whether a request of the central or an indication to it took longer than the ATT timeout </summary>
    public bool TimedOut => _attFailed.IsCancellationRequested;

    /// <summary> Completes once the link is down </summary>
    public Task<DisconnectInfo> Down => _down.Task;

    /// <summary> A request of the central arrived; it has to be answered within the ATT timeout, or the link is taken down </summary>
    /// <returns> Whether to serve it. A central waits for the answer to a request before it sends the next, so one that
    /// comes earlier is ignored, as is one after the timeout </returns>
    public bool TryStartRequest()
    {
        lock (_lock)
        {
            if (TimedOut || _request is not null || _down.Task.IsCompleted)
                return false;
            var request = new Transaction();
            _request = request;
            StartTimer(request);
            return true;
        }
    }

    /// <summary> Answers the request. It ends once the answer goes to the transport, before the next request can follow </summary>
    public void Answer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TAttPdu>(
        TAttPdu answer
    )
        where TAttPdu : IAttPdu, IBinaryWritable => _ = AnswerAsync(answer);

    private async Task AnswerAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TAttPdu
    >(TAttPdu answer)
        where TAttPdu : IAttPdu, IBinaryWritable
    {
        try
        {
            await Connection
                .SendGattPacketAsync(answer, onHandOff: EndRequest, CancellationToken.None, released: _attFailed)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is Hci.Exceptions.HciException or OperationCanceledException)
        {
            // The link went down or the request timed out: nobody waits for the answer
        }
    }

    /// <summary> The request is over: its answer goes to the transport, or it gets none as the central's connection ends </summary>
    public void EndRequest()
    {
        lock (_lock)
        {
            _request?.Timer?.Dispose();
            _request = null;
        }
    }

    /// <summary> The central wrote a CCCD; the core learns when notifications turn on or off </summary>
    /// <returns> Whether the value fits the characteristic; one that does not leaves the CCCD as it was </returns>
    public bool Configure(GattCharacteristicDefinition characteristic, ReadOnlySpan<byte> value)
    {
        ushort configuration = BinaryPrimitives.ReadUInt16LittleEndian(value);
        bool fits =
            (configuration & ~(NotificationBit | IndicationBit)) == 0
            && ((configuration & NotificationBit) == 0 || characteristic.Properties.HasFlag(GattProperty.Notify))
            && ((configuration & IndicationBit) == 0 || characteristic.Properties.HasFlag(GattProperty.Indicate));
        if (!fits)
            return false;
        bool wasOn;
        lock (_lock)
        {
            if (_down.Task.IsCompleted)
                return true;
            wasOn = IsOn(_configurations.GetValueOrDefault(characteristic));
            _configurations[characteristic] = configuration;
        }
        bool isOn = IsOn(configuration);
        if (isOn != wasOn)
            _sink.OnSubscriptionChanged(this, characteristic, isOn);
        return true;
    }

    /// <summary> The central wrote the CCCD of Service Changed, which only indicates </summary>
    /// <returns> Whether the value fits </returns>
    public bool ConfigureServiceChanged(ReadOnlySpan<byte> value)
    {
        ushort configuration = BinaryPrimitives.ReadUInt16LittleEndian(value);
        if ((configuration & ~IndicationBit) != 0)
            return false;
        lock (_lock)
            _serviceChangedConfiguration = configuration;
        return true;
    }

    /// <summary> The CCCD value of Service Changed this central wrote </summary>
    public byte[] ServiceChangedConfiguration
    {
        get
        {
            lock (_lock)
                return [(byte)_serviceChangedConfiguration, (byte)(_serviceChangedConfiguration >> 8)];
        }
    }

    /// <summary>
    /// Tells the central that services changed, if it turned Service Changed indications on. The range covers every
    /// handle, so the central discovers again. One indication waits for its confirmation; changes meanwhile are
    /// indicated once it came, if the central still wants them. A central that does not confirm within the ATT
    /// timeout gets no more indications, and its link is taken down
    /// </summary>
    public void IndicateServiceChanged()
    {
        var indication = new Transaction();
        lock (_lock)
        {
            if (TimedOut || _down.Task.IsCompleted || (_serviceChangedConfiguration & IndicationBit) == 0)
                return;
            if (_indication is not null)
            {
                _changedWhileIndicating = true;
                return;
            }
            _indication = indication;
        }
        _ = SendServiceChangedAsync(indication);
    }

    /// <summary> The central confirmed an indication </summary>
    public void OnIndicationConfirmed()
    {
        Transaction? next;
        lock (_lock)
        {
            if (TimedOut || _indication is not { } confirmed)
                return;
            confirmed.Timer?.Dispose();
            bool again =
                _changedWhileIndicating
                && (_serviceChangedConfiguration & IndicationBit) != 0
                && !_down.Task.IsCompleted;
            _changedWhileIndicating = false;
            next = again ? new Transaction() : null;
            _indication = next;
        }
        if (next is not null)
            _ = SendServiceChangedAsync(next);
    }

    private async Task SendServiceChangedAsync(Transaction indication)
    {
        if (_database.ServiceChangedHandle is not { } handle)
            return;
        try
        {
            await Connection
                .SendGattPacketAsync(
                    new AttHandleValueInd { Handle = handle, Value = new byte[] { 0x01, 0x00, 0xFF, 0xFF } },
                    onHandOff: () => StartIndicationTimer(indication),
                    CancellationToken.None,
                    released: _attFailed
                )
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is Hci.Exceptions.HciException or OperationCanceledException)
        {
            // The link went or goes down; the central discovers again when it reconnects
        }
    }

    // The ATT timeout starts once the indication goes to the transport, before its confirmation can arrive
    private void StartIndicationTimer(Transaction indication)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_indication, indication) && !_down.Task.IsCompleted)
                StartTimer(indication);
        }
    }

    // Under the lock
    private void StartTimer(Transaction transaction) =>
        transaction.Timer = _timeProvider.CreateTimer(
            _ => OnTransactionTimeout(transaction),
            state: null,
            AttTimeout,
            Timeout.InfiniteTimeSpan
        );

    private void OnTransactionTimeout(Transaction transaction)
    {
        lock (_lock)
        {
            // A timer that fired as its transaction ended belongs to one that is no longer outstanding
            bool isOutstanding = ReferenceEquals(_request, transaction) || ReferenceEquals(_indication, transaction);
            if (!isOutstanding || TimedOut || _down.Task.IsCompleted)
                return;
            // Under the lock, so disposal cannot come first; it only takes waiting PDUs out of the send queue
            _attFailure.Cancel();
        }
        _onTransactionTimeout(this);
    }

    /// <summary> The CCCD value this central wrote </summary>
    public byte[] ConfigurationOf(GattCharacteristicDefinition characteristic)
    {
        ushort configuration;
        lock (_lock)
            configuration = _configurations.GetValueOrDefault(characteristic);
        return [(byte)configuration, (byte)(configuration >> 8)];
    }

    /// <summary> Sends a notification once the controller has a buffer for it </summary>
    /// <exception cref="BleDisconnectedException"> ATT timed out, so the link is going down </exception>
    public async ValueTask NotifyAsync(
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        // Only a central that turned notifications on gets them, as a peripheral's stack decides
        bool isOn;
        lock (_lock)
            isOn = IsOn(_configurations.GetValueOrDefault(characteristic));
        if (!isOn)
            return;
        try
        {
            await Connection
                .SendGattPacketAsync(
                    new AttHandleValueNtf { Handle = _database.ValueHandleOf(characteristic), Value = value },
                    onHandOff: null,
                    cancellationToken,
                    released: _attFailed
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (TimedOut && !cancellationToken.IsCancellationRequested)
        {
            throw new BleDisconnectedException(new DisconnectInfo(DisconnectReason.AttTimeout), e);
        }
    }

    /// <summary> Takes the link down and waits until it is. A disconnect on its way is shared: the controller may refuse a second one </summary>
    public Task DisconnectAsync()
    {
        lock (_lock)
        {
            if (_disconnecting is { IsCompleted: false } running)
                return running;
            Task disconnecting = HciDisconnects.DisconnectAsync(Connection, Down);
            _disconnecting = disconnecting;
            return disconnecting;
        }
    }

    /// <summary> The link went down; returns false when it was down already </summary>
    public bool LinkDown(DisconnectInfo info) => _down.TrySetResult(info);

    private static readonly TimeSpan AttTimeout = TimeSpan.FromSeconds(30);
    private const ushort NotificationBit = 0b01;
    private const ushort IndicationBit = 0b10;

    // Notifications are on when the central set the notification bit; this backend sends no indications
    private static bool IsOn(ushort configuration) => (configuration & NotificationBit) != 0;

    public void Dispose()
    {
        lock (_lock)
        {
            _request?.Timer?.Dispose();
            _indication?.Timer?.Dispose();
            _attFailure.Dispose();
        }
        _server.Dispose();
    }

    /// <summary> An ATT transaction, i.e. a request or an indication; changes under the link's lock </summary>
    private sealed class Transaction
    {
        public ITimer? Timer { get; set; }
    }
}
