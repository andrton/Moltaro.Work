using System.Diagnostics.Metrics;
using Moltaro.Signals;

namespace Moltaro.Work.TestSupport.Doubles;

// The sets that one SignalHost applied, counted through the instrument moltaro.signals.sets of the host's own meter,
// so that a test sees how often the library set a signal, not only that a member was woken. A set of the host's
// in-process ISignals is applied before its task completes, so Value includes every such set whose task has
// completed. The test disposes it.
public sealed class SignalSetCount : IDisposable
{
    private readonly MeterListener _listener = new();

    // Written by the listener's callback on the thread of the set, read by the test.
    private long _value;

    public SignalSetCount(SignalHost host)
    {
        // Every host creates a meter of the same name, with the host as its scope: only this host's sets count.
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == SignalHost.MeterName
                && instrument.Name == "moltaro.signals.sets"
                && ReferenceEquals(instrument.Meter.Scope, host))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };

        _listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => Interlocked.Add(ref _value, measurement));
        _listener.Start();
    }

    public long Value => Interlocked.Read(ref _value);

    public void Dispose()
    {
        _listener.Dispose();
    }
}
