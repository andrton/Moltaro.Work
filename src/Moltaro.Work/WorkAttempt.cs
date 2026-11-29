namespace Moltaro.Work;

// One claim on a lane: the handler with a token of its own, which the stop, the attempt's timeout and a lost lease
// cancel, then the outcome written with the claim's fence.
internal sealed class WorkAttempt
{
    public WorkAttempt(WorkWorker worker, WorkClaim claim, DateTimeOffset claimSentAt, CancellationToken stoppingToken)
    {
        throw new NotSupportedException("An attempt of a worker is not implemented yet.");
    }

    // The claim of the attempt.
    public WorkClaim Claim => throw new NotSupportedException("An attempt of a worker is not implemented yet.");

    // When the last renewal of the lease was sent, by the client's clock.
    public DateTimeOffset RenewalSentAt => throw new NotSupportedException("An attempt of a worker is not implemented yet.");

    // Until the timeout came or the lease was lost.
    public bool Renewing => throw new NotSupportedException("An attempt of a worker is not implemented yet.");

    // A heartbeat sent at sentAt renewed the lease.
    public void Renewed(DateTimeOffset sentAt)
    {
        throw new NotSupportedException("An attempt of a worker is not implemented yet.");
    }

    // Cancels the handler's token; the lease is renewed no more.
    public void LoseLease()
    {
        throw new NotSupportedException("An attempt of a worker is not implemented yet.");
    }

    // The arguments of AttemptEnded once the write was done or refused; null when nothing is written; faulted with the
    // store's exception when the write failed.
    public Task<WorkAttemptEndedEventArgs?> RunAsync()
    {
        throw new NotSupportedException("An attempt of a worker is not implemented yet.");
    }
}
