using System.Diagnostics;
using System.Diagnostics.Metrics;
using Darp.Ble.Diagnostics;

namespace Darp.Ble.Tests.Diagnostics;

/// <summary> A listener that throws at each measurement or span it is there for, and counts them </summary>
internal sealed class ListenerFault : IDisposable
{
    private readonly IDisposable _listener;
    private int _count;

    private ListenerFault(Func<ListenerFault, IDisposable> listen) => _listener = listen(this);

    public InvalidOperationException Failure { get; } = new("The listener failed");

    public int Count => Volatile.Read(ref _count);

    public static ListenerFault OnMeasure(string instrumentName) =>
        new(fault =>
        {
            var listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (string.Equals(instrument.Name, instrumentName, StringComparison.Ordinal))
                        listener.EnableMeasurementEvents(instrument);
                },
            };
            listener.SetMeasurementEventCallback<double>((_, _, _, _) => fault.Throw());
            listener.SetMeasurementEventCallback<long>((_, _, _, _) => fault.Throw());
            listener.Start();
            return listener;
        });

    public static ListenerFault OnSpan(string name, bool atStart) =>
        new(fault =>
        {
            var listener = new ActivityListener
            {
                ShouldListenTo = source =>
                    string.Equals(source.Name, BleTelemetry.SourceName, StringComparison.Ordinal),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = activity => ThrowAt(activity, isStart: true),
                ActivityStopped = activity => ThrowAt(activity, isStart: false),
            };
            ActivitySource.AddActivityListener(listener);
            return listener;

            void ThrowAt(Activity activity, bool isStart)
            {
                if (isStart == atStart && string.Equals(activity.OperationName, name, StringComparison.Ordinal))
                    fault.Throw();
            }
        });

    public void Dispose() => _listener.Dispose();

    private void Throw()
    {
        Interlocked.Increment(ref _count);
        throw Failure;
    }
}
