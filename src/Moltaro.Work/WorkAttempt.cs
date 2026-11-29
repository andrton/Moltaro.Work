using Moltaro.Work.Policy;

namespace Moltaro.Work;

// One claim on a lane: the handler with a token of its own, which the stop, the attempt's timeout and a lost lease
// cancel, then the outcome written with the claim's fence.
//
// The worker's loop creates the attempt, reads Renewing and RenewalSentAt and calls Renewed and LoseLease; RunAsync runs
// on the thread pool. The timeout and the lease timer fire on timers of the client's clock, so that neither waits for
// the loop: a lease counts as lost at its end, whatever the loop is doing.
internal sealed class WorkAttempt
{
    private readonly WorkWorker _worker;

    // Cancelled at the attempt's timeout, which counts from the start of the attempt on its lane, where its handler
    // starts at once.
    private readonly CancellationTokenSource _timeout;

    // The token of the handler: the stop and the timeout are linked into it, and a lost lease cancels it.
    private readonly CancellationTokenSource _handlerToken;

    // Fires at the end of the lease, RenewalSentAt plus the lease duration, and asks LeasePolicy whether the lease is
    // lost; a renewal moves it.
    private readonly ITimer _leaseTimer;

    // Guards the fields below, which the loop, the lease timer and the end of RunAsync reach. The token is cancelled and
    // the lease timer changed only under it, after a check of _ended, so that neither follows the _ended that RunAsync
    // sets before it disposes them. The clock is read before it is taken.
    private readonly Lock _lock = new();

    private DateTimeOffset _renewalSentAt;

    private bool _leaseLost;

    private bool _ended;

    public WorkAttempt(WorkWorker worker, WorkClaim claim, DateTimeOffset claimSentAt, CancellationToken stoppingToken)
    {
        _worker = worker;
        _timeout = new CancellationTokenSource(worker.AttemptTimeout, worker.Client.TimeProvider);
        _handlerToken = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _timeout.Token);
        _renewalSentAt = claimSentAt;
        Claim = claim;

        // Created disarmed and armed once assigned, so that its callback never finds it unassigned.
        _leaseTimer = worker.Client.TimeProvider.CreateTimer(
            static state => ((WorkAttempt)state!).CheckLease(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        DateTimeOffset now = worker.Client.TimeProvider.GetUtcNow();

        lock (_lock)
        {
            _leaseTimer.Change(LeaseTimerDelay(claimSentAt, now), Timeout.InfiniteTimeSpan);
        }
    }

    // The claim of the attempt.
    public WorkClaim Claim { get; }

    // When the last renewal of the lease was sent, by the client's clock.
    public DateTimeOffset RenewalSentAt
    {
        get
        {
            lock (_lock)
            {
                return _renewalSentAt;
            }
        }
    }

    // Until the timeout came or the lease was lost.
    public bool Renewing
    {
        get
        {
            lock (_lock)
            {
                return !_leaseLost && !_timeout.IsCancellationRequested;
            }
        }
    }

    // A heartbeat sent at sentAt renewed the lease, whose end moves with it.
    public void Renewed(DateTimeOffset sentAt)
    {
        DateTimeOffset now = _worker.Client.TimeProvider.GetUtcNow();

        lock (_lock)
        {
            if (_ended || _leaseLost)
            {
                return;
            }

            _renewalSentAt = sentAt;
            _leaseTimer.Change(LeaseTimerDelay(sentAt, now), Timeout.InfiniteTimeSpan);
        }
    }

    // Cancels the handler's token; the lease is renewed no more. The handler's callbacks run on the thread pool, not on
    // the thread that loses the lease.
    public void LoseLease()
    {
        lock (_lock)
        {
            _leaseLost = true;

            if (!_ended)
            {
                _ = _handlerToken.CancelAsync();
            }
        }
    }

    // The arguments of AttemptEnded once the write was done or refused; null when nothing is written; faulted with the
    // store's exception when the write failed.
    public async Task<WorkAttemptEndedEventArgs?> RunAsync()
    {
        try
        {
            WorkHandlerResult? result = await HandleAsync().ConfigureAwait(false);

            // Until S9 writes the other outcomes, an attempt that did not complete leaves its item to its lease.
            if (result?.Kind != WorkHandlerResultEnum.Completed)
            {
                return null;
            }

            // The write is not cancelled by the stop: after the stop each outcome is written once (W9).
            bool completed = await _worker.Client.Store.CompleteAsync(Claim, CancellationToken.None).ConfigureAwait(false);
            WorkAttemptOutcomeEnum outcome = completed ? WorkAttemptOutcomeEnum.Completed : WorkAttemptOutcomeEnum.Refused;

            return new WorkAttemptEndedEventArgs(Claim.Item, outcome, reason: null, exception: null);
        }
        finally
        {
            lock (_lock)
            {
                _ended = true;
            }

            await _leaseTimer.DisposeAsync().ConfigureAwait(false);
            _handlerToken.Dispose();
            _timeout.Dispose();
        }
    }

    // The handler's result, or null for a failure: an exception, or a null result.
    private async Task<WorkHandlerResult?> HandleAsync()
    {
        try
        {
            return await _worker.Handler.HandleAsync(Claim.Item, _handlerToken.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The lease timer's callback, on a timer's thread. A renewal sent meanwhile moved the lease's end, and the timer
    // with it.
    private void CheckLease()
    {
        DateTimeOffset now = _worker.Client.TimeProvider.GetUtcNow();

        lock (_lock)
        {
            if (_ended || _leaseLost)
            {
                return;
            }

            if (LeasePolicy.IsLost(now, _renewalSentAt, _worker.LeaseDuration))
            {
                _leaseLost = true;
                _ = _handlerToken.CancelAsync();
            }
            else
            {
                // A timer that fired early, at the longest timer of TimeProvider, or for a renewal that has moved since.
                _leaseTimer.Change(LeaseTimerDelay(_renewalSentAt, now), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private TimeSpan LeaseTimerDelay(DateTimeOffset renewalSentAt, DateTimeOffset now)
    {
        return TimerDelay.Until(renewalSentAt + _worker.LeaseDuration, now);
    }
}
