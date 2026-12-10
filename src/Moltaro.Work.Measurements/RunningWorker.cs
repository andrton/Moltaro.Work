using System.Diagnostics.Metrics;

namespace Moltaro.Work.Measurements;

// One worker of a queue, running from its start until it is disposed, as an application runs one. It counts the
// attempts the worker completed, from AttemptEnded, and the looks it took, from the gauge of the depth that each look
// records, so that a measurement waits for what the worker did instead of guessing how long it takes. The worker raises
// and records on its loop while the measurement waits, so both may happen on any thread. A failure of the database
// never stops a worker: it is written to the error output, and the worker tries again after its failure delay.
internal sealed class RunningWorker : IAsyncDisposable
{
    private const string DepthInstrument = "moltaro.work.depth";

    private const string QueueTag = "moltaro.work.queue";

    private readonly CancellationTokenSource _stop = new();

    private readonly MeterListener _listener = new();

    private readonly string _queueName;

    private readonly Task _run;

    // Guards _completed, _looks, _looksAtCompletion and _waits.
    private readonly Lock _lock = new();

    // The looks taken when each completion was reported, by its number less one. AttemptEnded is raised on the
    // worker's loop before the look that follows the attempt, so a later look is one after that completion.
    private readonly List<int> _looksAtCompletion = [];

    private readonly List<(Func<bool> Reached, TaskCompletionSource Done)> _waits = [];

    private int _completed;

    private int _looks;

    private RunningWorker(WorkWorker worker)
    {
        _queueName = worker.Queue.Name;

        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == WorkMetrics.MeterName && instrument.Name == DepthInstrument)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };

        _listener.SetMeasurementEventCallback<long>((_, _, tags, _) => AddLook(tags));
        _listener.Start();

        worker.AttemptEnded += (_, ended) =>
        {
            if (ended.Outcome == WorkAttemptOutcomeEnum.Completed)
            {
                AddCompleted();
            }
        };

        worker.Failed += (_, failed) =>
            Console.Error.WriteLine($"  The worker of {worker.Queue.Name} failed and tries again: {failed.Exception.Message}");

        _run = worker.RunAsync(_stop.Token);
    }

    // The attempts the worker completed so far.
    public int Completed
    {
        get
        {
            lock (_lock)
            {
                return _completed;
            }
        }
    }

    public static RunningWorker Start(WorkClient client, WorkQueue queue, IWorkHandler handler, WorkWorkerOptions? options)
    {
        return new RunningWorker(new WorkWorker(client, queue, handler, options));
    }

    // A worker of a batch handler, whose AttemptEnded is raised once per item, so Completed counts items as above.
    public static RunningWorker Start(WorkClient client, WorkQueue queue, IWorkBatchHandler handler, WorkWorkerOptions options)
    {
        return new RunningWorker(new WorkWorker(client, queue, handler, options));
    }

    // Completes once the worker has completed count attempts; at once if it already has.
    public Task WaitForCompletedAsync(int count, CancellationToken cancellationToken)
    {
        return WaitAsync(() => _completed >= count, cancellationToken);
    }

    // Completes once the worker's first look has returned, which its first pass ends with: it then waits idle.
    public Task WaitForFirstLookAsync(CancellationToken cancellationToken)
    {
        return WaitAsync(() => _looks >= 1, cancellationToken);
    }

    // Completes once the worker has completed count attempts and the look after the last of them has returned: with
    // nothing more to claim, it then waits idle.
    public Task WaitForLookAfterCompletedAsync(int count, CancellationToken cancellationToken)
    {
        return WaitAsync(() => _completed >= count && _looks > _looksAtCompletion[count - 1], cancellationToken);
    }

    // Stops the worker as an application does when it ends, and waits until its run has ended.
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _run;
        _listener.Dispose();
        _stop.Dispose();
    }

    // Completes once reached holds, which is read under the lock; at once if it already does.
    private Task WaitAsync(Func<bool> reached, CancellationToken cancellationToken)
    {
        // Continuations run asynchronously, so that the measurement never goes on inside the worker's raise.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            if (reached())
            {
                return Task.CompletedTask;
            }

            _waits.Add((reached, done));
        }

        return done.Task.WaitAsync(cancellationToken);
    }

    private void AddCompleted()
    {
        lock (_lock)
        {
            _completed++;
            _looksAtCompletion.Add(_looks);
            Release();
        }
    }

    private void AddLook(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (tag.Key == QueueTag && Equals(tag.Value, _queueName))
            {
                lock (_lock)
                {
                    _looks++;
                    Release();
                }

                return;
            }
        }
    }

    // Completes every wait whose condition now holds. Called under the lock.
    private void Release()
    {
        for (int index = _waits.Count - 1; index >= 0; index--)
        {
            if (_waits[index].Reached())
            {
                _waits[index].Done.SetResult();
                _waits.RemoveAt(index);
            }
        }
    }
}
