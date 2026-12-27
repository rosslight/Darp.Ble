namespace Darp.Ble.Connections;

/// <summary> App code the peripheral role runs and waits for when it closes: a handler of a central, or the disposal of its state </summary>
/// <remarks> It flows with the app's awaits and the work the app starts, and is over once the library's call into the app returned </remarks>
internal sealed class HandlerScope : IDisposable
{
    private static readonly AsyncLocal<HandlerScope?> Current = new();

    // Null once the app's code returned. Work it left behind may read it on any thread and may keep the scope for as long as
    // the app runs, e.g. a timer, but not the adapter
    private volatile BlePeripheral? _peripheral;

    private HandlerScope(BlePeripheral peripheral)
    {
        _peripheral = peripheral;
    }

    /// <summary> Starts the scope in the calling async method, which disposes it once the app's code returned </summary>
    public static HandlerScope Enter(BlePeripheral peripheral)
    {
        var scope = new HandlerScope(peripheral);
        Current.Value = scope;
        return scope;
    }

    /// <summary> Whether the caller is app code the peripheral waits for, so it cannot wait for the peripheral's handlers in turn </summary>
    public static bool IsInside(BlePeripheral peripheral) => ReferenceEquals(Current.Value?._peripheral, peripheral);

    public void Dispose() => _peripheral = null;
}
