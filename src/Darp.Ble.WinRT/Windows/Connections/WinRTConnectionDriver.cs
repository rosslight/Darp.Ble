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

    // How often the peer's services changed since the connect, or a closed object said so. Objects found before are replaced
    private int _serviceChanges;
    private bool _accessGranted;
    private int _ended;

    public WinRTConnectionDriver(BluetoothLEDevice device, GattSession session, IConnectionSink sink)
    {
        _device = device;
        _session = session;
        _sink = sink;
        // Only a service holds something to release
        _services = new(
            _found,
            s => (s.AttributeHandle, s.Uuid),
            s => new WinRTRemoteService(this, s),
            (service, s) => service.Renew(s),
            s => s.Dispose()
        );
        _characteristics = new(
            _found,
            c => (c.AttributeHandle, c.Uuid),
            c => new WinRTRemoteCharacteristic(this, c),
            (characteristic, c) => characteristic.Renew(c),
            release: null
        );
        _descriptors = new(
            _found,
            d => (d.AttributeHandle, d.Uuid),
            d => new WinRTRemoteDescriptor(this, d),
            (descriptor, d) => descriptor.Renew(d),
            release: null
        );
        _device.ConnectionStatusChanged += OnConnectionStatusChanged;
        _device.GattServicesChanged += OnServicesChanged;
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

    /// <summary> How often the services were discovered </summary>
    public int ServiceDiscoveries { get; private set; }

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
        IReadOnlyList<WinRTRemoteService> services = _services.Wrap(result.Services, source: _serviceChanges)
            ?? throw Ended();
        ServiceDiscoveries++;
        return services;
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

    /// <summary> Wraps the characteristics discovered through an object of their service; their wrappers receive the notifications </summary>
    public IReadOnlyList<WinRTRemoteCharacteristic> WrapCharacteristics(
        WinRTRemoteService service,
        GattDeviceService source,
        IReadOnlyList<GattCharacteristic> characteristics
    ) => _characteristics.Wrap(characteristics, source, service) ?? throw Ended();

    /// <summary> Wraps the descriptors discovered through an object of their characteristic </summary>
    public IReadOnlyList<WinRTRemoteDescriptor> WrapDescriptors(
        WinRTRemoteCharacteristic characteristic,
        GattCharacteristic source,
        IReadOnlyList<GattDescriptor> descriptors
    ) => _descriptors.Wrap(descriptors, source, characteristic) ?? throw Ended();

    /// <summary> Whether a wrapper still stands for an attribute, as far as the last discoveries tell </summary>
    public bool IsFound(object attribute) => _found.Contains(attribute);

    /// <summary>
    /// Runs a Windows call on the object a wrapper has. An object of an earlier discovery must not reach what took over its
    /// handle, and Windows closes such objects when the peer changes its services
    /// </summary>
    /// <exception cref="GattException"> The attribute has to be discovered again (<see cref="GattErrorKind.NotFound"/>): a later discovery no longer found it, or Windows closed its object </exception>
    public async Task<T> CallAsync<T>(object attribute, BleUuid uuid, Func<Task<T>> call)
    {
        if (!IsFound(attribute))
            throw new GattException(
                GattErrorKind.NotFound,
                $"The peer's services changed and {uuid} is no longer where it was; discover it again"
            );
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Counts as a change, so the next discovery replaces the object, whatever Windows reported
            Interlocked.Increment(ref _serviceChanges);
            throw new GattException(
                GattErrorKind.NotFound,
                $"The peer's services changed and Windows closed {uuid}; discover the services again, and what is needed of them"
            );
        }
    }

    /// <summary> A discovery Windows answered after this connection ended; the core reports the end instead </summary>
    private static BleException Ended() => new("The connection ended before Windows answered");

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus is BluetoothConnectionStatus.Disconnected)
            LinkDown(DisconnectReason.RemoteRequest);
    }

    // Without a change, the objects of a new discovery are released and the earlier ones go on. That assumes two things
    // Windows' documentation does not say: releasing the new objects leaves the earlier ones usable, and this event comes
    // before Windows answers the discovery that follows a change. Measured on Windows 11, it comes while that discovery
    // runs, so the count is read once its result is there. If one is wrong, a call meets a closed object, which CallAsync
    // reports
    private void OnServicesChanged(BluetoothLEDevice sender, object args) => Interlocked.Increment(ref _serviceChanges);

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
        Run(() => _device.GattServicesChanged -= OnServicesChanged);
        Run(() => _session.SessionStatusChanged -= OnSessionStatusChanged);
        Run(() => _session.MaxPduSizeChanged -= OnMaxPduSizeChanged);
        foreach (WinRTRemoteCharacteristic characteristic in _characteristics.End().Wrappers)
            Run(characteristic.Detach);
        foreach (GattDeviceService service in _services.End().Natives)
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
