namespace Moltaro.Work;

// The attempts on a worker's lanes and their leases; its members are called on the worker's loop only.
internal sealed class WorkLanes
{
    public WorkLanes(WorkWorker worker, CancellationToken stoppingToken)
    {
        throw new NotSupportedException("The lanes of a worker are not implemented yet.");
    }

    // The lanes that run no attempt.
    public int Free => throw new NotSupportedException("The lanes of a worker are not implemented yet.");

    // Starts an attempt of the claim on a free lane; claimSentAt is when the claim was sent, by the client's clock.
    public void Start(WorkClaim claim, DateTimeOffset claimSentAt)
    {
        throw new NotSupportedException("The lanes of a worker are not implemented yet.");
    }

    // Completes when an attempt has ended, its lane free again, as its RunAsync completed.
    public Task<WorkAttemptEndedEventArgs?> WaitForEndAsync(CancellationToken cancellationToken)
    {
        throw new NotSupportedException("The lanes of a worker are not implemented yet.");
    }

    // One HeartbeatAsync for the attempts still renewed; cancels the handler of each that the fence refused or whose
    // lease LeasePolicy counts as lost; one neither renewed nor refused keeps its last renewal. The store's exception
    // propagates.
    public Task HeartbeatAsync(CancellationToken cancellationToken)
    {
        throw new NotSupportedException("The heartbeat of a worker is not implemented yet.");
    }
}
