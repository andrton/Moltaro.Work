using Moltaro.Work.Policy;

namespace Moltaro.Work;

// The lease of one claim of an attempt: a token source on the client's clock, cancelled at the end of the lease, as
// LeasePolicy gives it, which a renewal moves, or at once when the heartbeat refused the claim. A lease that ended stays
// ended, so that its claim is renewed no more. The members run on the worker's loop, but Ended, which RunAsync of the
// attempt reads once the handler returned; the attempt disposes the lease when WorkLanes disposes it.
internal sealed class WorkLease : IDisposable
{
    private readonly WorkWorker _worker;

    private readonly CancellationTokenSource _lease;

    public WorkLease(WorkWorker worker, WorkClaim claim, DateTimeOffset claimSentAt)
    {
        _worker = worker;
        _lease = new CancellationTokenSource(LeaseDelay(claimSentAt), worker.Client.TimeProvider);
        RenewalSentAt = claimSentAt;
        Claim = claim;
    }

    // The claim whose lease this is.
    public WorkClaim Claim { get; }

    // When the last renewal of the lease was sent, by the client's clock.
    public DateTimeOffset RenewalSentAt { get; private set; }

    // Cancelled once the lease ended or was lost.
    public CancellationToken Token => _lease.Token;

    // Whether the lease ended or was lost.
    public bool Ended => _lease.IsCancellationRequested;

    // A heartbeat sent at sentAt renewed the lease, whose end moves with it. A lease that has ended stays ended.
    public void Renewed(DateTimeOffset sentAt)
    {
        RenewalSentAt = sentAt;
        _lease.CancelAfter(LeaseDelay(sentAt));
    }

    // Ends the lease at once. CancelAsync marks the source cancelled before it returns and runs the callbacks of the
    // handler's token on the thread pool, not on the loop.
    public void Lose()
    {
        _ = _lease.CancelAsync();
    }

    // The token source, and with it the timer of the lease.
    public void Dispose()
    {
        _lease.Dispose();
    }

    // The delay of the token source, from now to the end of a lease renewed at renewalSentAt. A lease is at most the
    // longest timer of TimeProvider, so the source never fires early.
    private TimeSpan LeaseDelay(DateTimeOffset renewalSentAt)
    {
        DateTimeOffset leaseEnd = LeasePolicy.GetLeaseEnd(renewalSentAt, _worker.LeaseDuration);

        return TimerDelay.Until(leaseEnd, _worker.Client.TimeProvider.GetUtcNow());
    }
}
