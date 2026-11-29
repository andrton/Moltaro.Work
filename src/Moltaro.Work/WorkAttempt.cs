namespace Moltaro.Work;

// One claim on a lane: the handler with a token of its own, which the stop, the attempt's timeout and a lost lease
// cancel, then the outcome written with the claim's fence.
//
// The worker's loop creates the attempt, reads Renewing and RenewalSentAt and calls Renewed and LoseLease; RunAsync runs
// on the thread pool. The timeout fires on a timer of the client's clock.
internal sealed class WorkAttempt
{
    private readonly WorkWorker _worker;

    // Cancelled at the attempt's timeout, which counts from the start of the attempt on its lane, where its handler
    // starts at once.
    private readonly CancellationTokenSource _timeout;

    // The token of the handler: the stop and the timeout are linked into it, and LoseLease cancels it.
    private readonly CancellationTokenSource _handlerToken;

    // Guards _ended against LoseLease, so that the token is never cancelled after RunAsync disposed it.
    private readonly Lock _lock = new();

    private bool _ended;

    // Read and written on the worker's loop only.
    private bool _leaseLost;

    public WorkAttempt(WorkWorker worker, WorkClaim claim, DateTimeOffset claimSentAt, CancellationToken stoppingToken)
    {
        _worker = worker;
        _timeout = new CancellationTokenSource(worker.AttemptTimeout, worker.Client.TimeProvider);
        _handlerToken = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _timeout.Token);
        Claim = claim;
        RenewalSentAt = claimSentAt;
    }

    // The claim of the attempt.
    public WorkClaim Claim { get; }

    // When the last renewal of the lease was sent, by the client's clock.
    public DateTimeOffset RenewalSentAt { get; private set; }

    // Until the timeout came or the lease was lost.
    public bool Renewing => !_leaseLost && !_timeout.IsCancellationRequested;

    // A heartbeat sent at sentAt renewed the lease.
    public void Renewed(DateTimeOffset sentAt)
    {
        RenewalSentAt = sentAt;
    }

    // Cancels the handler's token; the lease is renewed no more. The handler's callbacks run on the thread pool, not on
    // the worker's loop.
    public void LoseLease()
    {
        _leaseLost = true;

        lock (_lock)
        {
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
}
