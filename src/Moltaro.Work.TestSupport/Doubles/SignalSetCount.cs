using System.Diagnostics.Metrics;
using Moltaro.Signals;

namespace Moltaro.Work.TestSupport.Doubles;

// The sets that one SignalHost applied, counted through the instrument moltaro.signals.sets of the host's own meter,
// so that a test sees how often the library set a signal, not only that a member was woken. A set of the host's
// in-process ISignals is applied before its task completes, so Value includes every such set whose task has
// completed. The host counts a set after it completed the waits of the members it woke, so a test that saw a member
// woken by a set it did not await waits for the count with WaitForAsync before it reads Value. The test disposes it.
public sealed class SignalSetCount : IDisposable
{
    private readonly MeterListener _listener = new();

    // Guards _value and _waits, which the listener's callback writes on the thread of the set and the test reads.
    private readonly Lock _gate = new();

    private long _value;

    // The waits of WaitForAsync not reached yet, each with the count it waits for.
    private readonly List<(long Count, TaskCompletionSource Reached)> _waits = [];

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

        _listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => Add(measurement));
        _listener.Start();
    }

    public long Value
    {
        get
        {
            lock (_gate)
            {
                return _value;
            }
        }
    }

    // Completes once the host has counted at least count sets.
    public Task WaitForAsync(long count, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_value >= count)
            {
                return Task.CompletedTask;
            }

            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waits.Add((count, reached));

            return reached.Task.WaitAsync(cancellationToken);
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
    }

    private void Add(long measurement)
    {
        lock (_gate)
        {
            _value += measurement;

            foreach ((long count, TaskCompletionSource reached) in _waits.Where(wait => wait.Count <= _value))
            {
                reached.TrySetResult();
            }

            _waits.RemoveAll(wait => wait.Count <= _value);
        }
    }
}
