namespace Darp.Ble.WinRT.Gatt;

/// <summary>
/// Hands the requests of a central over in the order Windows raised them. Windows raises a request before its value is
/// there, and the values of requests that came in close together arrive in any order.
/// Without Windows types, so it builds and is tested without Windows
/// </summary>
internal sealed class RequestOrder
{
    private readonly Lock _lock = new();
    private Task _last = Task.CompletedTask;

    /// <summary> Takes the next turn. It is disposed once its request was handed over, or will not be </summary>
    public Turn Take()
    {
        lock (_lock)
        {
            var turn = new Turn(_last);
            // Behind the earlier ones too: a request given up early must not let the next one pass them
            _last = Task.WhenAll(_last, turn.Ended);
            return turn;
        }
    }

    /// <summary> A request's place in the order </summary>
    internal sealed class Turn(Task earlier) : IDisposable
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary> Completes once every earlier turn ended; never fails </summary>
        public Task Earlier { get; } = earlier;

        internal Task Ended => _ended.Task;

        public void Dispose() => _ended.TrySetResult();
    }
}
