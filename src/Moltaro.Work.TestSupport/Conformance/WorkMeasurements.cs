using System.Diagnostics.Metrics;

namespace Moltaro.Work.TestSupport.Conformance;

// The measurements of the meter of Moltaro.Work that carry the tag of one queue, as a collector sees them: a
// MeterListener that listens from its creation to its dispose. The cases of a run measure at the same time, each with
// queues of its own name, so a measurement of another queue, or one without the tag, is left out. The workers measure
// on their loops while the case reads, so both may happen on any thread. The case disposes it.
public sealed class WorkMeasurements : IDisposable
{
    private const string QueueTag = "moltaro.work.queue";

    private readonly MeterListener _listener = new();

    private readonly string _queueName;

    // Guards _values: the values of each instrument by its name, in the order they were measured.
    private readonly Lock _lock = new();

    private readonly Dictionary<string, List<double>> _values = [];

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
                }

                return;
            }
        }
    }
}
