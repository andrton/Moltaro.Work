namespace Moltaro.Work.Measurements;

// One worker of a queue, running from its start until it is disposed, as an application runs one, which counts the
// attempts it completed. The worker raises AttemptEnded on its loop while the measurement waits, so both may happen on
// any thread. A failure of the database never stops a worker: it is written to the error output, and the worker tries
// again after its failure delay.
internal sealed class RunningWorker : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();

    private readonly Task _run;

    // Guards _completed and _waits.
    private readonly Lock _lock = new();

    private readonly List<(int Count, TaskCompletionSource Reached)> _waits = [];

    private int _completed;

    private RunningWorker(WorkWorker worker)
    {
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

    // Completes once the worker has completed count attempts; at once if it already has.
    public Task WaitForCompletedAsync(int count, CancellationToken cancellationToken)
    {
        // Continuations run asynchronously, so that the measurement never goes on inside the worker's raise.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            if (_completed >= count)
            {
                return Task.CompletedTask;
            }

            _waits.Add((count, reached));
        }

        return reached.Task.WaitAsync(cancellationToken);
    }

    // Stops the worker as an application does when it ends, and waits until its run has ended.
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _run;
        _stop.Dispose();
    }

    private void AddCompleted()
    {
        lock (_lock)
        {
            _completed++;

            for (int index = _waits.Count - 1; index >= 0; index--)
            {
                if (_waits[index].Count <= _completed)
                {
                    _waits[index].Reached.SetResult();
                    _waits.RemoveAt(index);
                }
            }
        }
    }
}
