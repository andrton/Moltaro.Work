using System.Threading.Channels;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// A worker of one queue that runs for one case of the suite, over a store of the run's database and an in-process
// signal host, as an application runs one. It keeps every attempt that AttemptEnded reports, in order, so that the case
// waits for the next one; stopping it stops the worker as an application does and waits for its run to end.
public sealed class ConformanceWorker : IAsyncDisposable
{
    private readonly SignalHost _signals;

    private readonly CancellationTokenSource _stop = new();

    // Written on the worker's loop, read by the case.
    private readonly Channel<WorkAttemptEndedEventArgs> _attempts = Channel.CreateUnbounded<WorkAttemptEndedEventArgs>();

    private readonly Task _run;

    private ConformanceWorker(IWorkStore store, WorkQueue queue, IWorkHandler handler, WorkWorkerOptions? options)
    {
        _signals = LoopbackSignalHost.Create();

        var worker = new WorkWorker(new WorkClient(store, _signals), queue, handler, options);
        worker.AttemptEnded += (_, ended) => _attempts.Writer.TryWrite(ended);

        _run = worker.RunAsync(_stop.Token);
    }

    // Creates the worker and starts its run.
    public static ConformanceWorker Start(
        IWorkStore store,
        WorkQueue queue,
        IWorkHandler handler,
        WorkWorkerOptions? options = null)
    {
        return new ConformanceWorker(store, queue, handler, options);
    }

    // The next attempt that ended, in the order the worker reported them.
    public async Task<WorkAttemptEndedEventArgs> NextAttemptEndedAsync(CancellationToken cancellationToken)
    {
        return await _attempts.Reader.ReadAsync(cancellationToken);
    }

    // Stops the worker and waits until its run has ended; a run that failed reports its exception here.
    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await _run;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _signals.DisposeAsync();
        _stop.Dispose();
    }
}
