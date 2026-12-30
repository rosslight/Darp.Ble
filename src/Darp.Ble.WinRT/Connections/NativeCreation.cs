namespace Darp.Ble.WinRT.Connections;

/// <summary>
/// Waits for Windows to create an object that holds a link. Cancelling such a call does not stop it for certain, and once
/// its task is cancelled, an object that is created all the same reaches nobody: it would keep the link, also one of a later
/// connection to the device, until a garbage collection. So only the wait is cancelled, and an object that comes too late is
/// released. Works on tasks, so it builds and is tested without Windows
/// </summary>
internal static class NativeCreation
{
    /// <summary> Waits for the object; the caller owns it then </summary>
    /// <param name="creating"> The call, started without the token </param>
    /// <param name="cancellationToken"> Ends the wait at once </param>
    public static async Task<T> WaitAsync<T>(Task<T> creating, CancellationToken cancellationToken)
        where T : IDisposable?
    {
        try
        {
            return await creating.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = ReleaseAsync(creating);
            throw;
        }
    }

    private static async Task ReleaseAsync<T>(Task<T> creating)
        where T : IDisposable?
    {
        // A creation that fails after the wait was given up has nothing to release, and nobody to tell
        await ((Task)creating).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (creating.IsCompletedSuccessfully)
            (await creating.ConfigureAwait(false))?.Dispose();
    }
}
