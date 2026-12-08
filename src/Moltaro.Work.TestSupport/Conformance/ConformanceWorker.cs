using System.Threading.Channels;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// A worker of one queue that runs for one case of the suite, as an application runs one, over a handler of one item or
// a batch handler: over a store of the database and a signal host of its own on the system clock, or over a client of
// the case, whose signal host and FakeClock the case shares with other workers and moves itself. It keeps every attempt
// that AttemptEnded reports and every failure that Failed reports, in order, so that the case waits for the next one;
// stopping it stops the worker as an application does and waits for its run to end.
public sealed class ConformanceWorker : IAsyncDisposable
{
    // The signal host the worker made for itself, which it disposes; null over a client of the case.
    private readonly SignalHost? _signals;

    private readonly CancellationTokenSource _stop = new();

    // Written on the worker's loop, read by the case.
    private readonly Channel<WorkAttemptEndedEventArgs> _attempts = Channel.CreateUnbounded<WorkAttemptEndedEventArgs>();

    private readonly Channel<WorkWorkerFailedEventArgs> _failures = Channel.CreateUnbounded<WorkWorkerFailedEventArgs>();

    private readonly Task _run;

    private ConformanceWorker(WorkWorker worker, SignalHost? signals)
    {
        _signals = signals;

        worker.AttemptEnded += (_, ended) => _attempts.Writer.TryWrite(ended);
        worker.Failed += (_, failed) => _failures.Writer.TryWrite(failed);

        _run = worker.RunAsync(_stop.Token);
    }

    // Creates the worker over store and a signal host of its own on the system clock, and starts its run.
    public static ConformanceWorker Start(
        IWorkStore store,
        WorkQueue queue,
        IWorkHandler handler,
        WorkWorkerOptions? options = null)
    {
        SignalHost signals = LoopbackSignalHost.Create();

        return new ConformanceWorker(new WorkWorker(new WorkClient(store, signals), queue, handler, options), signals);
    }

    // Creates the worker over the client of the case, and starts its run. The case disposes the client's signal host.
    public static ConformanceWorker Start(
        WorkClient client,
        WorkQueue queue,
        IWorkHandler handler,
        WorkWorkerOptions? options = null)
    {
        return new ConformanceWorker(new WorkWorker(client, queue, handler, options), signals: null);
    }

    // As above, over a batch handler.
    public static ConformanceWorker Start(
        WorkClient client,
        WorkQueue queue,
        IWorkBatchHandler handler,
        WorkWorkerOptions? options = null)
    {
        return new ConformanceWorker(new WorkWorker(client, queue, handler, options), signals: null);
    }

    // The next attempt that ended, in the order the worker reported them.
    public async Task<WorkAttemptEndedEventArgs> NextAttemptEndedAsync(CancellationToken cancellationToken)
    {
        return await _attempts.Reader.ReadAsync(cancellationToken);
    }

    // The next failure that the worker reported.
    public async Task<WorkWorkerFailedEventArgs> NextFailureAsync(CancellationToken cancellationToken)
    {
        return await _failures.Reader.ReadAsync(cancellationToken);
    }

    // Stops the worker and waits until its run has ended; a run that failed reports its exception here.
    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await _run;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync();
        }
        finally
        {
            if (_signals is not null)
            {
                await _signals.DisposeAsync();
            }

            _stop.Dispose();
        }
    }
}
