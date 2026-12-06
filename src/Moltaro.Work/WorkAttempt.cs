using System.Diagnostics;
using Moltaro.Work.Policy;

namespace Moltaro.Work;

// One claim on a lane: the handler with a token of its own, which the stop, the attempt's timeout and the end of the
// lease cancel, then the outcome written with the claim's fence, as AttemptPolicy decides it.
//
// Its members but RunAsync run on the worker's loop; RunAsync runs on the thread pool. The timeout and the lease are
// token sources on the client's clock, so that neither waits for the loop: the handler's token is cancelled at the
// lease's end, whatever the loop is doing. The loop owns the sources: WorkLanes disposes the attempt when it takes it
// out, so that no renewal meets a disposed source, and RunAsync disposes nothing.
internal sealed class WorkAttempt : IDisposable
{
    private readonly WorkWorker _worker;

    private readonly CancellationToken _stoppingToken;

    // Cancelled at the attempt's timeout, which counts from the start of the attempt on its lane, where its handler
    // starts at once.
    private readonly CancellationTokenSource _timeout;

    // Cancelled at the end of the lease, as LeasePolicy gives it, which a renewal moves, or at once when the lease is
    // lost.
    private readonly CancellationTokenSource _lease;

    // The token of the handler, which links the stop, the timeout and the lease.
    private readonly CancellationTokenSource _handlerToken;

    public WorkAttempt(WorkWorker worker, WorkClaim claim, DateTimeOffset claimSentAt, CancellationToken stoppingToken)
    {
        TimeProvider clock = worker.Client.TimeProvider;

        _worker = worker;
        _stoppingToken = stoppingToken;
        _timeout = new CancellationTokenSource(worker.AttemptTimeout, clock);
        _lease = new CancellationTokenSource(LeaseDelay(claimSentAt), clock);
        _handlerToken = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _timeout.Token, _lease.Token);
        RenewalSentAt = claimSentAt;
        Claim = claim;
    }

    // The claim of the attempt.
    public WorkClaim Claim { get; }

    // When the last renewal of the lease was sent, by the client's clock.
    public DateTimeOffset RenewalSentAt { get; private set; }

    // Until the timeout came or the lease ended or was lost.
    public bool Renewing => !_timeout.IsCancellationRequested && !_lease.IsCancellationRequested;

    // A heartbeat sent at sentAt renewed the lease, whose end moves with it. A lease that has ended stays ended.
    public void Renewed(DateTimeOffset sentAt)
    {
        RenewalSentAt = sentAt;
        _lease.CancelAfter(LeaseDelay(sentAt));
    }

    // Ends the lease at once: the handler's token is cancelled, and the lease is renewed no more. The handler's
    // callbacks run on the thread pool, not on the loop.
    public void LoseLease()
    {
        _ = _lease.CancelAsync();
    }

    // The arguments of AttemptEnded once the write was done or refused, faulted with the store's exception when the
    // write failed; every attempt writes once. A write does not take the stop's token: after the stop each outcome is
    // written once.
    public async Task<WorkAttemptEndedEventArgs> RunAsync()
    {
        WorkItem item = Claim.Item;
        WorkQueue queue = _worker.Queue;

        if (AttemptPolicy.IsBeyondLimit(item.Attempt, queue.AttemptLimit))
        {
            string beyond = $"Attempt {item.Attempt} is beyond the attempt limit of {queue.AttemptLimit}: "
                + "the lease of the attempt before it ended without an outcome.";

            return await GiveUpAsync(beyond, failure: null).ConfigureAwait(false);
        }

        (WorkHandlerResult? result, Exception? failure) = await HandleAsync().ConfigureAwait(false);

        AttemptEndEnum end = result?.Kind switch
        {
            WorkHandlerResultEnum.Completed => AttemptEndEnum.Completed,
            WorkHandlerResultEnum.GiveUp => AttemptEndEnum.GiveUp,
            WorkHandlerResultEnum.Retry or null => AttemptEndEnum.Retry,
            WorkHandlerResultEnum.Defer => AttemptEndEnum.Defer,
            _ => throw new UnreachableException(),
        };

        AttemptWriteEnum write = AttemptPolicy.GetWrite(end, item.Attempt, queue.AttemptLimit, _stoppingToken.IsCancellationRequested);

        return write switch
        {
            AttemptWriteEnum.Complete => await CompleteAsync().ConfigureAwait(false),
            AttemptWriteEnum.Retry => await RetryAsync(ReasonOf(result, failure), failure).ConfigureAwait(false),
            AttemptWriteEnum.GiveUp => await GiveUpAsync(ReasonOf(result, failure), failure).ConfigureAwait(false),
            AttemptWriteEnum.Release => await ReleaseAsync(failure).ConfigureAwait(false),
            AttemptWriteEnum.Defer => await DeferAsync(result!.Delay!.Value).ConfigureAwait(false),
            _ => throw new UnreachableException(),
        };
    }

    // Its token sources, and with them the timers of the timeout and the lease.
    public void Dispose()
    {
        _handlerToken.Dispose();
        _lease.Dispose();
        _timeout.Dispose();
    }

    // The handler's result, or its failure: what it threw, or a null result. A failure once the timeout has come is
    // recorded as the timeout, with that failure as its inner exception.
    private async Task<(WorkHandlerResult? Result, Exception? Failure)> HandleAsync()
    {
        Exception failure;

        try
        {
            WorkHandlerResult? result = await _worker.Handler.HandleAsync(Claim.Item, _handlerToken.Token).ConfigureAwait(false);

            if (result is not null)
            {
                return (result, null);
            }

            failure = new InvalidOperationException("The handler returned no result.");
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (_timeout.IsCancellationRequested)
        {
            failure = new TimeoutException($"The attempt ran longer than its AttemptTimeout of {_worker.AttemptTimeout}.", failure);
        }

        return (null, failure);
    }

    private async Task<WorkAttemptEndedEventArgs> CompleteAsync()
    {
        bool completed = await _worker.Client.Store.CompleteAsync(null, Claim, CancellationToken.None).ConfigureAwait(false);

        return Ended(completed ? WorkAttemptOutcomeEnum.Completed : WorkAttemptOutcomeEnum.Refused, reason: null, exception: null);
    }

    // The retry's delay is the backoff of its attempt, counted from the database's now.
    private async Task<WorkAttemptEndedEventArgs> RetryAsync(string reason, Exception? failure)
    {
        WorkQueue queue = _worker.Queue;
        TimeSpan delay = AttemptPolicy.GetRetryDelay(Claim.Item.Attempt, queue.RetryDelay, queue.MaxRetryDelay);
        bool retried = await _worker.Client.Store.RetryAsync(null, Claim, delay, reason, CancellationToken.None).ConfigureAwait(false);

        return retried
            ? Ended(WorkAttemptOutcomeEnum.Retried, reason, failure, delay)
            : Ended(WorkAttemptOutcomeEnum.Refused, reason: null, failure);
    }

    private async Task<WorkAttemptEndedEventArgs> GiveUpAsync(string reason, Exception? failure)
    {
        bool givenUp = await _worker.Client.Store.GiveUpAsync(null, Claim, reason, CancellationToken.None).ConfigureAwait(false);

        return givenUp
            ? Ended(WorkAttemptOutcomeEnum.Dead, reason, failure)
            : Ended(WorkAttemptOutcomeEnum.Refused, reason: null, failure);
    }

    private async Task<WorkAttemptEndedEventArgs> ReleaseAsync(Exception? failure)
    {
        bool released = await _worker.Client.Store.ReleaseAsync(null, Claim, TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);

        return Ended(released ? WorkAttemptOutcomeEnum.Released : WorkAttemptOutcomeEnum.Refused, reason: null, failure);
    }

    // A defer is a release with the handler's delay, counted from the database's now; it writes no reason.
    private async Task<WorkAttemptEndedEventArgs> DeferAsync(TimeSpan delay)
    {
        bool deferred = await _worker.Client.Store.ReleaseAsync(null, Claim, delay, CancellationToken.None).ConfigureAwait(false);

        return deferred
            ? Ended(WorkAttemptOutcomeEnum.Deferred, reason: null, exception: null, delay)
            : Ended(WorkAttemptOutcomeEnum.Refused, reason: null, exception: null);
    }

    // The arguments of AttemptEnded, with the delay that the write of the outcome counted, if any.
    private WorkAttemptEndedEventArgs Ended(
        WorkAttemptOutcomeEnum outcome,
        string? reason,
        Exception? exception,
        TimeSpan? delay = null)
    {
        return new WorkAttemptEndedEventArgs(Claim.Item, outcome, reason, exception, delay);
    }

    // The reason of a retry or a give-up: the handler's own, the text of the failure, or the sentence of a retry without
    // a reason; cut to what the store keeps.
    private static string ReasonOf(WorkHandlerResult? result, Exception? failure)
    {
        string reason = result?.Reason ?? failure?.ToString() ?? "The handler asked for a retry.";

        return WorkChecks.CutReason(reason);
    }

    // The delay of the lease's token source, from now to the end of a lease renewed at renewalSentAt. A lease is at most
    // the longest timer of TimeProvider, so the source never fires early.
    private TimeSpan LeaseDelay(DateTimeOffset renewalSentAt)
    {
        DateTimeOffset leaseEnd = LeasePolicy.GetLeaseEnd(renewalSentAt, _worker.LeaseDuration);

        return TimerDelay.Until(leaseEnd, _worker.Client.TimeProvider.GetUtcNow());
    }
}
