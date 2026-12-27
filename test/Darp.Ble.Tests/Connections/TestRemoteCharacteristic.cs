using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gatt;

namespace Darp.Ble.Tests.Connections;

/// <summary> A characteristic whose reads and writes without response wait until the test answers or accepts them </summary>
internal sealed class TestRemoteCharacteristic(TestConnectionDriver connection) : IRemoteCharacteristicDriver
{
    private readonly TestConnectionDriver _connection = connection;
    private readonly TestRemoteDescriptor _description = new();

    public BleUuid Uuid { get; } = BleUuid.FromUInt16(0x2A19);

    public GattProperty Properties => GattProperty.Read | GattProperty.WriteWithoutResponse | GattProperty.Notify;

    public bool NotificationsMayBeOff { get; set; }

    public async Task<byte[]> ReadAsync(GattRequest request) =>
        (byte[]?)await _connection.HandOver("read", request).Done.ConfigureAwait(false) ?? [];

    public Task WriteAsync(ReadOnlyMemory<byte> value, GattRequest request) =>
        throw new NotSupportedException("Not used by the tests");

    public Task<IReadOnlyList<IRemoteDescriptorDriver>> DiscoverDescriptorsAsync(GattRequest request) =>
        Task.FromResult<IReadOnlyList<IRemoteDescriptorDriver>>([_description]);

    public Task SetNotificationsAsync(bool enabled, GattRequest request) =>
        _connection.HandOver(enabled ? "enable" : "disable", request).Done;

    /// <summary> When true, writes without response are accepted at once, as with free buffer space </summary>
    public bool AcceptCommandsAtOnce { get; set; }

    /// <summary>
    /// Whether a write without response the caller cancels ends with the connection's token, as when the connection ended
    /// just before
    /// </summary>
    public bool CancelsWithConnectionToken { get; set; }

    /// <summary> Waits for buffer space until the test accepts it, honouring the caller's token meanwhile </summary>
    public ValueTask WriteWithoutResponseAsync(
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken,
        CancellationToken connectionClosed
    )
    {
        // A separate method for the slow path, so the fast path allocates no closure
        return AcceptCommandsAtOnce ? ValueTask.CompletedTask : HoldCommand(cancellationToken, connectionClosed);
    }

    private ValueTask HoldCommand(CancellationToken cancellationToken, CancellationToken connectionClosed)
    {
        PendingRequest pending = _connection.HandOverCommand();
        CancellationToken endsWith = CancelsWithConnectionToken ? connectionClosed : cancellationToken;
        cancellationToken.Register(() => pending.Fail(new OperationCanceledException(endsWith)));
        return new ValueTask(pending.Done);
    }
}
