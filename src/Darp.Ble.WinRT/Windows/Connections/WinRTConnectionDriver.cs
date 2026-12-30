using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.WinRT.Gatt;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace Darp.Ble.WinRT.Connections;

/// <summary>
/// This app's session with a peripheral. Ending it releases the session; Windows keeps the physical link while
/// another app uses the device
/// </summary>
internal sealed class WinRTConnectionDriver : IConnectionDriver
{
    private const int DefaultMtu = 23;

    // Twice the longest delay measured from the session going active to Windows reporting a larger MTU
    private static readonly TimeSpan MtuWait = TimeSpan.FromMilliseconds(500);

    private readonly BluetoothLEDevice _device;
    private readonly GattSession _session;
    private readonly IConnectionSink _sink;

    // One object per attribute, so every discovery returns the same ones and notifications find them
    private readonly AttributeWrappers<GattDeviceService, WinRTRemoteService> _services;
    private readonly AttributeWrappers<GattCharacteristic, WinRTRemoteCharacteristic> _characteristics;
    private readonly AttributeWrappers<GattDescriptor, WinRTRemoteDescriptor> _descriptors;
    private readonly FoundAttributes _found = new();
    private bool _accessGranted;
    private int _ended;

    public WinRTConnectionDriver(BluetoothLEDevice device, GattSession session, IConnectionSink sink)
    {
        _device = device;
        _session = session;
        _sink = sink;
        // A service that arrives after the end is released; the others hold nothing to release
        _services = new(
            _found,
            s => (s.AttributeHandle, s.Uuid),
            s => new WinRTRemoteService(this, s),
            s => s.Dispose()
        );
        _characteristics = new(
            _found,
            c => (c.AttributeHandle, c.Uuid),
            c => new WinRTRemoteCharacteristic(this, c),
            _ => { }
        );
        _descriptors = new(_found, d => (d.AttributeHandle, d.Uuid), d => new WinRTRemoteDescriptor(this, d), _ => { });
        _device.ConnectionStatusChanged += OnConnectionStatusChanged;
        _session.SessionStatusChanged += OnSessionStatusChanged;
        _session.MaxPduSizeChanged += OnMaxPduSizeChanged;
        // The link may have ended before the handlers were attached
        if (
            _device.ConnectionStatus is BluetoothConnectionStatus.Disconnected
            || _session.SessionStatus is GattSessionStatus.Closed
        )
            LinkDown(DisconnectReason.RemoteRequest);
    }

    public IConnectionSink Sink => _sink;

    /// <summary>
    /// Waits briefly for the MTU Windows exchanges itself, about 0.2 s after the session is active, so the connection
    /// starts with it. Windows reports only a larger MTU: a peer that keeps the default costs the whole wait, and an
    /// MTU that grows after the wait still reaches the sink
    /// </summary>
    public async Task<int> ExchangeMtuAsync(int clientMtu, GattRequest request)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(GattSession sender, object args) => changed.TrySetResult();
        _session.MaxPduSizeChanged += OnChanged;
        try
        {
            // Nothing is sent, so the wait ends with the request
            if (_session.MaxPduSize <= DefaultMtu)
                await changed.Task.WaitAsync(MtuWait, request.HandOffToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The peer keeps the default MTU, or Windows exchanges later
        }
        finally
        {
            _session.MaxPduSizeChanged -= OnChanged;
        }
        return _session.MaxPduSize;
    }

    public async Task<IReadOnlyList<IRemoteServiceDriver>> DiscoverServicesAsync(GattRequest request)
    {
        await EnsureAccessAsync(request).ConfigureAwait(false);
        GattDeviceServicesResult result = await NativeCall
            .RunAsync(request, () => _device.GetGattServicesAsync(BluetoothCacheMode.Uncached))
            .ConfigureAwait(false);
        ThrowIfFailed(result.Status, result.ProtocolError, "discover services");
        return _services.Wrap(result.Services) ?? throw Ended();
    }

    /// <summary> Windows asks the user once whether the app may use the device </summary>
    private async Task EnsureAccessAsync(GattRequest request)
    {
        if (_accessGranted)
            return;
        // Nothing is sent yet, so the wait for the user's answer ends with the request
        DeviceAccessStatus status = await _device
            .RequestAccessAsync()
            .AsTask(request.HandOffToken)
            .ConfigureAwait(false);
        if (status is not DeviceAccessStatus.Allowed)
            throw new BleException($"Windows does not allow access to the device: {status}");
        _accessGranted = true;
    }

    /// <summary> Wraps discovered characteristics; their wrappers receive the notifications </summary>
    public IReadOnlyList<WinRTRemoteCharacteristic> WrapCharacteristics(
        WinRTRemoteService service,
        IReadOnlyList<GattCharacteristic> characteristics
    ) => _characteristics.Wrap(characteristics, service) ?? throw Ended();

    /// <summary> Wraps discovered descriptors </summary>
    public IReadOnlyList<WinRTRemoteDescriptor> WrapDescriptors(
        WinRTRemoteCharacteristic characteristic,
        IReadOnlyList<GattDescriptor> descriptors
    ) => _descriptors.Wrap(descriptors, characteristic) ?? throw Ended();

    /// <summary> Whether a wrapper still stands for an attribute, as far as the last discoveries tell </summary>
    public bool IsFound(object attribute) => _found.Contains(attribute);

    /// <summary> Keeps an object of an earlier discovery from reaching what took over its handle </summary>
    /// <exception cref="GattException"> A later discovery no longer found the attribute (<see cref="GattErrorKind.NotFound"/>) </exception>
    public void ThrowIfGone(object attribute, BleUuid uuid)
    {
        if (!IsFound(attribute))
            throw new GattException(
                GattErrorKind.NotFound,
                $"The peer's services changed and {uuid} is no longer where it was; discover it again"
            );
    }

    /// <summary> A discovery Windows answered after this connection ended; the core reports the end instead </summary>
    private static BleException Ended() => new("The connection ended before Windows answered");

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus is BluetoothConnectionStatus.Disconnected)
            LinkDown(DisconnectReason.RemoteRequest);
    }

    private void OnMaxPduSizeChanged(GattSession sender, object args) => _sink.OnMtuChanged(sender.MaxPduSize);

    private void OnSessionStatusChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
    {
        if (args.Status is GattSessionStatus.Closed)
            LinkDown(DisconnectReason.RemoteRequest);
    }

    /// <summary>
    /// Fails with the peer's ATT error, the lost link or Windows' refusal. A device Windows cannot reach ends the
    /// connection: it is reported first, so the core fails the request as a disconnect
    /// </summary>
    public void ThrowIfFailed(GattCommunicationStatus status, byte? protocolError, string action)
    {
        switch (status)
        {
            case GattCommunicationStatus.Success:
                return;
            case GattCommunicationStatus.ProtocolError:
                throw new GattException(
                    (GattProtocolStatus)(protocolError ?? (byte)GattProtocolStatus.UnlikelyError),
                    $"The peer answered {action} with {protocolError}"
                );
            case GattCommunicationStatus.Unreachable:
                LinkDown(DisconnectReason.LinkLost);
                throw new BleException($"Windows could not reach the device to {action}");
            default:
                // AccessDenied: Windows does not let this app use the device. No lost link, so the connection stays
                throw new BleException(
                    $"Windows refused to {action}: {status}",
                    isTransient: false,
                    nativeCode: (int)status,
                    innerException: null
                );
        }
    }

    /// <summary> Reports the end once. Windows' status events tell no reason; the peer or the link ended the connection </summary>
    private void LinkDown(DisconnectReason reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
            _sink.OnDisconnected(new DisconnectInfo(reason));
    }

    /// <summary> Nothing to wait for: the disposal that follows releases the session, which lets go of the link. A call that is with Windows already ends when Windows answers it, or gives it up 30 s after it was sent, and the link stays up until then </summary>
    public Task DisconnectAsync() => Task.CompletedTask;

    /// <summary> Releases this app's part without waiting for the physical link. It runs once, so every step runs, whatever failed before: a session, device or service that is left would keep the link </summary>
    /// <exception cref="AggregateException"> Steps that failed </exception>
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _ended, 1);
        List<Exception> failures = [];
        Run(() => _device.ConnectionStatusChanged -= OnConnectionStatusChanged);
        Run(() => _session.SessionStatusChanged -= OnSessionStatusChanged);
        Run(() => _session.MaxPduSizeChanged -= OnMaxPduSizeChanged);
        foreach (WinRTRemoteCharacteristic characteristic in _characteristics.End())
            Run(characteristic.Detach);
        foreach (WinRTRemoteService service in _services.End())
            Run(service.Dispose);
        Run(() => _session.MaintainConnection = false);
        Run(_session.Dispose);
        Run(_device.Dispose);
        return failures.Count == 0
            ? ValueTask.CompletedTask
            : throw new AggregateException("Windows did not release all of the connection", failures);

        void Run(Action step)
        {
            try
            {
                step();
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }
    }
}
