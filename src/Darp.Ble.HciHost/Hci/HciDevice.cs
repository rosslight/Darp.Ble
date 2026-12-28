using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.Hci.Transport;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci;

using HciHost = Darp.Ble.Hci.Host.HciHost;

/// <summary>
/// Represents an L2CAP payload together with its channel identifier.
/// </summary>
/// <param name="channelId">The L2CAP channel identifier.</param>
/// <param name="pdu">The L2CAP payload.</param>
internal readonly ref struct L2CapPdu(ushort channelId, ReadOnlySpan<byte> pdu)
{
    /// <summary>Gets the L2CAP channel identifier.</summary>
    public ushort ChannelId { get; } = channelId;

    /// <summary>Gets the L2CAP payload.</summary>
    public ReadOnlySpan<byte> Pdu { get; } = pdu;
}

/// <summary>
/// Represents the payload of a generic HCI event packet.
/// </summary>
[BinaryObject]
internal readonly partial struct HciPacketEvent
{
    /// <summary>Gets the event code reported by the controller.</summary>
    public required HciEventCode EventCode { get; init; }

    /// <summary>Gets the number of bytes contained in <see cref="DataBytes"/>.</summary>
    public required byte ParameterTotalLength { get; init; }

    /// <summary>Gets the raw event parameter bytes.</summary>
    [BinaryLength(nameof(ParameterTotalLength))]
    public required ReadOnlyMemory<byte> DataBytes { get; init; }
}

/// <summary>
/// Represents a BLE HCI device together with its host, transport, and active connections.
/// </summary>
internal sealed class HciDevice : IAsyncDisposable
{
    private readonly ITransportLayer _transportLayer;
    private readonly ILoggerFactory? _loggerFactory;
    private bool _isInitializing;
    private readonly ConcurrentDictionary<ushort, AclConnection> _connections = [];

    /// <summary>Gets the HCI host used to send commands and receive events.</summary>
    public HciHost Host { get; }

    /// <summary>Gets the GATT server exposed by this device.</summary>
    public GattServer GattServer { get; }
    internal ILogger? Logger { get; }

    internal bool IsDisposed { get; private set; }

    /// <summary>Gets the currently configured random device address.</summary>
    public ulong Address { get; private set; }

    /// <summary>Gets the settings used for controller and protocol timeouts.</summary>
    public HciSettings Settings { get; }

    /// <summary>The clock of every timeout</summary>
    public TimeProvider TimeProvider { get; }

    /// <summary>
    /// Initializes a new HCI device wrapper.
    /// </summary>
    /// <param name="transportLayer">The transport used to exchange packets with the controller.</param>
    /// <param name="randomAddress">The initial random device address.</param>
    /// <param name="settings">The settings used for controller and protocol timeouts.</param>
    /// <param name="timeProvider">The clock of every timeout</param>
    /// <param name="loggerFactory">An optional logger factory.</param>
    public HciDevice(
        ITransportLayer transportLayer,
        ulong randomAddress,
        HciSettings settings,
        TimeProvider timeProvider,
        ILoggerFactory? loggerFactory
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(timeProvider);
        TimeProvider = timeProvider;
        _transportLayer = transportLayer;
        _loggerFactory = loggerFactory;
        Address = randomAddress;
        Settings = settings;
        Logger = loggerFactory?.CreateLogger<HciDevice>();
        Host = new HciHost(this, transportLayer, loggerFactory?.CreateLogger<HciHost>());
        GattServer = new GattServer(this, loggerFactory?.CreateLogger<GattServer>());
    }

    /// <summary>Initializes the host and prepares the controller for use.</summary>
    /// <param name="token">Cancels initialization while waiting for controller responses.</param>
    /// <returns>A task that completes when the device has been initialized.</returns>
    /// <exception cref="HciCommandFailedException">The controller rejected a command the host depends on.</exception>
    public async Task InitializeAsync(CancellationToken token)
    {
        if (_isInitializing)
            throw new InvalidOperationException("Already initialized");
        try
        {
            _isInitializing = true;
            await Host.ResetAsync(token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _isInitializing = false;
            throw;
        }
    }

    /// <summary>Attempts to retrieve an active ACL connection by its handle.</summary>
    /// <param name="connectionHandle">The connection handle to look up.</param>
    /// <param name="connection">The matching connection when the lookup succeeds.</param>
    /// <returns><see langword="true"/> when the connection exists; otherwise, <see langword="false"/>.</returns>
    public bool TryGetConnection(ushort connectionHandle, [NotNullWhen(true)] out AclConnection? connection)
    {
        return _connections.TryGetValue(connectionHandle, out connection);
    }

    /// <summary> The links that are up </summary>
    internal IReadOnlyCollection<AclConnection> Connections => [.. _connections.Values];

    internal void RemoveConnection(ushort connectionHandle, HciCommandStatus? reason)
    {
        if (!_connections.TryRemove(connectionHandle, out AclConnection? removedConnection))
            return;
        // The controller freed the link's buffers; frames still waiting for one fail
        Host.AclPacketQueue.Flush(
            removedConnection.Link,
            new HciException($"The link 0x{connectionHandle:X3} went down: {reason}")
        );
        removedConnection.Dispose();
    }

    internal void OnHciLeEnhancedConnectionCompleteV1EventPacket(HciLeEnhancedConnectionCompleteV1Event evt)
    {
        // A failed or cancelled attempt has no connection
        if (evt.Status is not HciCommandStatus.Success)
            return;
        LinkParameters parameters = LinkParameters.FromUnits(
            evt.ConnectionInterval,
            evt.PeripheralLatency,
            evt.SupervisionTimeout
        );
        var connection = new AclConnection(
            this,
            evt.ConnectionHandle,
            Address,
            evt.PeerAddress,
            evt.Role,
            parameters,
            _loggerFactory
        )
        {
            PeerAddressType = evt.PeerAddressType,
        };
        bool isAdded = _connections.TryAdd(evt.ConnectionHandle, connection);
        Debug.Assert(isAdded, $"Connection {connection.ConnectionHandle} could not be registered at host!");
    }

    /// <summary>Sets the random device address used by the controller.</summary>
    /// <param name="randomAddress">The new random address to configure.</param>
    /// <param name="cancellationToken">Cancels the command while waiting for the controller response.</param>
    /// <returns>A task that completes when the address has been applied.</returns>
    /// <exception cref="HciCommandFailedException">The controller rejected the address, e.g. while it scans or connects; <see cref="Address"/> is unchanged.</exception>
    public async Task SetRandomAddressAsync(ulong randomAddress, CancellationToken cancellationToken)
    {
        CommandOutcome outcome = await TrySetRandomAddressAsync(randomAddress, cancellationToken).ConfigureAwait(false);
        if (!outcome.IsAccepted)
            throw outcome.ToException(cancellationToken);
    }

    /// <summary> Sets the random address; <see cref="Address"/> stays as it is when that fails </summary>
    internal async Task<CommandOutcome> TrySetRandomAddressAsync(ulong randomAddress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (!_isInitializing)
        {
            Address = randomAddress;
            return new CommandOutcome(HciOpCode.HCI_LE_Set_Random_Address, CommandResult.Accepted);
        }
        (CommandOutcome outcome, _) = await Host.RunCommandAsync<
            HciLeSetRandomAddressCommand,
            HciLeSetRandomAddressResult
        >(new HciLeSetRandomAddressCommand(randomAddress), onAnswered: null, cancellationToken)
            .ConfigureAwait(false);
        if (outcome.IsAccepted)
            Address = randomAddress;
        return outcome;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        IsDisposed = true;
        try
        {
            Host.StopWatchingLinks();
            Host.Close();
        }
        finally
        {
            // Also when the app's clock throws, or the connection to the controller would stay open
            await _transportLayer.DisposeAsync().ConfigureAwait(false);
        }
    }
}
