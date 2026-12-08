using Moltaro.Work.Policy;

namespace Moltaro.Work;

// One report of a dead item on a lane: HandleDeadAsync of the handler or of the batch handler, with a token of its own,
// which the stop and the end of the report's lease cancel, then the report's completion once the call succeeded.
//
// RunAsync runs on the thread pool; the other members run on the worker's loop. A report has no heartbeat: its lease
// ends LeaseDuration after its take was sent, by the client's clock, as LeasePolicy gives it, when another take may
// return it. The lease is a token source on the client's clock, so that the call's token is cancelled at the lease's
// end whatever the loop is doing. The loop owns the sources: WorkLanes disposes the report when it takes it out, and
// RunAsync disposes nothing.
internal sealed class WorkReport : IDisposable
{
    private readonly WorkWorker _worker;

    // Cancelled at the end of the report's lease.
    private readonly CancellationTokenSource _lease;

    // The token of the call, which links the stop and the lease.
    private readonly CancellationTokenSource _callToken;

    public WorkReport(
        WorkWorker worker,
        WorkDeadReport report,
        DateTimeOffset takeSentAt,
        DateTimeOffset takenAt,
        CancellationToken stoppingToken)
    {
        TimeProvider clock = worker.Client.TimeProvider;
        DateTimeOffset leaseEnd = LeasePolicy.GetLeaseEnd(takeSentAt, worker.LeaseDuration);

        _worker = worker;
        _lease = new CancellationTokenSource(TimerDelay.Until(leaseEnd, clock.GetUtcNow()), clock);
        _callToken = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _lease.Token);
        Report = report;
        TakenAt = takenAt;
    }

    // The report as the take returned it.
    public WorkDeadReport Report { get; }

    // The client's now once the take had returned, from which a report that failed is due again after LeaseDuration.
    public DateTimeOffset TakenAt { get; }

    // The failure of the call: what HandleDeadAsync threw, or a null task; null once the call succeeded and its
    // completion was written, also one that ended after the lease or the stop. The completion's false, when another
    // taker completed the report or a later death of the item replaced it, is not reported. A completion that failed
    // faults the task with the store's exception; it does not take the stop's token, so that a call that succeeded is
    // completed once.
    public async Task<Exception?> RunAsync()
    {
        Exception? failure = await CallAsync().ConfigureAwait(false);

        if (failure is null)
        {
            await _worker.Client.Store.CompleteReportAsync(Report, CancellationToken.None).ConfigureAwait(false);
        }

        return failure;
    }

    // Its token sources, and with them the timer of the lease.
    public void Dispose()
    {
        _callToken.Dispose();
        _lease.Dispose();
    }

    private async Task<Exception?> CallAsync()
    {
        try
        {
            Task? call = _worker.Handler is { } handler
                ? handler.HandleDeadAsync(Report.Item, Report.Reason, _callToken.Token)
                : _worker.BatchHandler!.HandleDeadAsync(Report.Item, Report.Reason, _callToken.Token);

            if (call is null)
            {
                return new InvalidOperationException("The handler's HandleDeadAsync returned no task.");
            }

            await call.ConfigureAwait(false);

            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }
}
