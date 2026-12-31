using Darp.Ble.Backends;

namespace Darp.Ble.Tests.Connections;

/// <summary> An operation the core handed to the test connection; the test plays the peer and the controller </summary>
internal sealed class PendingRequest(string kind, GattRequest? request)
{
    private readonly GattRequest? _request = request;
    private readonly TaskCompletionSource<object?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary> What the core asked for, e.g. "discovery", "read" or "command" </summary>
    public string Kind { get; } = kind;

    public Task<object?> Done => _done.Task;

    private GattRequest Request =>
        _request ?? throw new InvalidOperationException("A write without response has no request");

    /// <summary> The controller sent a transaction of the request </summary>
    public void Send() => Request.OnTransactionSent();

    /// <summary> The peer answered a transaction, and the request needs another one </summary>
    public void AnswerPart() => Request.OnTransactionAnswered();

    /// <summary> The peer answered the last transaction </summary>
    public void Answer(object? result = null)
    {
        Request.OnTransactionAnswered();
        _done.TrySetResult(result);
    }

    /// <summary> The controller accepted a write without response </summary>
    public void Accept() => _done.TrySetResult(null);

    public void Fail(Exception exception) => _done.TrySetException(exception);
}
