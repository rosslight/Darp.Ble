using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Utils.Messaging;

namespace Darp.Ble.HciHost.Connections;

/// <summary> Waits for the controller to report that it could not take a link down after it accepted the disconnect </summary>
internal sealed partial class DisconnectAttempt : IDisposable
{
    private readonly AclConnection _connection;
    private readonly IDisposable _subscription;
    private readonly TaskCompletionSource<HciCommandStatus> _failed = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary> Listens from now on, so a fast answer cannot be missed </summary>
    public DisconnectAttempt(AclConnection connection)
    {
        _connection = connection;
        _subscription = connection.Device.Host.Subscribe(this);
    }

    /// <summary> Completes with the controller's status when the link stays up; never when it goes down </summary>
    public Task<HciCommandStatus> Failed => _failed.Task;

    [MessageSink]
    private void OnDisconnectionComplete(HciDisconnectionCompleteEvent hciEvent)
    {
        if (
            hciEvent.ConnectionHandle == _connection.ConnectionHandle
            && hciEvent.Status is not HciCommandStatus.Success
        )
        {
            _failed.TrySetResult(hciEvent.Status);
        }
    }

    public void Dispose() => _subscription.Dispose();
}
