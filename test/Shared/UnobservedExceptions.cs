namespace Darp.Ble.Testing;

/// <summary> Finds exceptions of tasks nobody looked at, which an app sees in <see cref="TaskScheduler.UnobservedTaskException"/> </summary>
internal static class UnobservedExceptions
{
    /// <summary> Runs the action and collects the tasks it left behind </summary>
    /// <param name="action"> The action; it has to let go of everything it started </param>
    /// <param name="isFromAction"> Tells the action's exceptions from those of tests that run at the same time </param>
    public static async Task<IReadOnlyList<Exception>> FindAsync(Func<Task> action, Func<Exception, bool> isFromAction)
    {
        List<Exception> found = [];
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await action();
            // The last tasks may still be ending
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
        lock (found)
            return [.. found];

        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            lock (found)
                found.AddRange(args.Exception.Flatten().InnerExceptions.Where(isFromAction));
        }
    }
}
