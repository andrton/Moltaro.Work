using System.Diagnostics.Metrics;

namespace Moltaro.Work.TestSupport.Conformance;

// The measurements of the meter of Moltaro.Work that carry the tag of one queue, as a collector sees them: a
// MeterListener that listens from its creation to its dispose. The cases of a run measure at the same time, each with
// queues of its own name, so a measurement of another queue, or one without the tag, is left out. The workers measure
// on their loops while the case reads, so both may happen on any thread. A case waits for a number of measurements with
// WaitForCountAsync; it never polls. The case disposes it.
public sealed class WorkMeasurements : IDisposable
{
    private const string QueueTag = "moltaro.work.queue";

    private readonly MeterListener _listener = new();

    private readonly string _queueName;

    // Guards _values, the values of each instrument by its name, in the order they were measured, and _waits.
    private readonly Lock _lock = new();

    private readonly Dictionary<string, List<double>> _values = [];

    private readonly List<(string Instrument, int Count, TaskCompletionSource Reached)> _waits = [];

    public WorkMeasurements(WorkQueue queue)
    {
        _queueName = queue.Name;
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == WorkMetrics.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };

        _listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) => Add(instrument, measurement, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) => Add(instrument, measurement, tags));
        _listener.Start();
    }

    // The sum of the measurements of the instrument, 0 when there is none.
    public double Sum(string instrument)
    {
        lock (_lock)
        {
            return _values.TryGetValue(instrument, out List<double>? values) ? values.Sum() : 0;
        }
    }

    // The number of the measurements of the instrument.
    public int Count(string instrument)
    {
        lock (_lock)
        {
            return _values.TryGetValue(instrument, out List<double>? values) ? values.Count : 0;
        }
    }

    // The last measurement of the instrument, or null when there is none.
    public double? Last(string instrument)
    {
        lock (_lock)
        {
            return _values.TryGetValue(instrument, out List<double>? values) ? values[^1] : null;
        }
    }

    // Completes once the instrument has count measurements; at once if it already has. A worker measures the gauges of
    // a look after its statement returned, so a case waits with it until a look has returned.
    public Task WaitForCountAsync(string instrument, int count, CancellationToken cancellationToken)
    {
        // Continuations run asynchronously, so that a case never goes on inside the worker's call that measured.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            if (_values.TryGetValue(instrument, out List<double>? values) && values.Count >= count)
            {
                return Task.CompletedTask;
            }

            _waits.Add((instrument, count, reached));
        }

        return reached.Task.WaitAsync(cancellationToken);
    }

    public void Dispose()
    {
        _listener.Dispose();
    }

    private void Add(Instrument instrument, double measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (tag.Key == QueueTag && Equals(tag.Value, _queueName))
            {
                lock (_lock)
                {
                    if (!_values.TryGetValue(instrument.Name, out List<double>? values))
                    {
                        values = [];
                        _values[instrument.Name] = values;
                    }

                    values.Add(measurement);

                    for (int index = _waits.Count - 1; index >= 0; index--)
                    {
                        if (_waits[index].Instrument == instrument.Name && _waits[index].Count <= values.Count)
                        {
                            _waits[index].Reached.SetResult();
                            _waits.RemoveAt(index);
                        }
                    }
                }

                return;
            }
        }
    }
}
