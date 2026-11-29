using Moltaro.Work.Policy;

namespace Moltaro.Work;

// The attempts on a worker's lanes and their leases; its members are called on the worker's loop only.
internal sealed class WorkLanes
{
    private readonly WorkWorker _worker;

    private readonly CancellationToken _stoppingToken;

    // The run of each attempt on a lane, with its attempt. Only the worker's loop reads and changes it: the loop awaits
    // WaitForEndAsync and HeartbeatAsync to their end before it calls another member.
    private readonly Dictionary<Task<WorkAttemptEndedEventArgs?>, WorkAttempt> _running = [];

    public WorkLanes(WorkWorker worker, CancellationToken stoppingToken)
    {
        _worker = worker;
        _stoppingToken = stoppingToken;
    }

    // The lanes that run no attempt.
    public int Free => _worker.Lanes - _running.Count;

    // Starts an attempt of the claim on a free lane; claimSentAt is when the claim was sent, by the client's clock. The
    // attempt runs on the thread pool, so that no handler runs on the worker's loop.
    public void Start(WorkClaim claim, DateTimeOffset claimSentAt)
    {
        var attempt = new WorkAttempt(_worker, claim, claimSentAt, _stoppingToken);

        _running.Add(Task.Run(attempt.RunAsync), attempt);
    }

    // Completes when an attempt has ended, its lane free again, as its RunAsync completed.
    public async Task<WorkAttemptEndedEventArgs?> WaitForEndAsync(CancellationToken cancellationToken)
    {
        Task<WorkAttemptEndedEventArgs?> ended = await Task.WhenAny(_running.Keys).WaitAsync(cancellationToken).ConfigureAwait(false);

        _running.Remove(ended);

        return await ended.ConfigureAwait(false);
    }

    // One HeartbeatAsync for the attempts still renewed; cancels the handler of each that the fence refused or whose
    // lease LeasePolicy counts as lost; one neither renewed nor refused keeps its last renewal. The store's exception
    // propagates.
    public async Task HeartbeatAsync(CancellationToken cancellationToken)
    {
        // The heartbeat reports objects of the claims it was given, which a claim's own equality, by reference, finds.
        Dictionary<WorkClaim, WorkAttempt> renewing = _running.Values
            .Where(attempt => attempt.Renewing)
            .ToDictionary(attempt => attempt.Claim);

        if (renewing.Count == 0)
        {
            return;
        }

        DateTimeOffset sentAt = _worker.Client.TimeProvider.GetUtcNow();

        try
        {
            WorkHeartbeatResult heartbeat = await _worker.Client.Store
                .HeartbeatAsync([.. renewing.Keys], _worker.LeaseDuration, cancellationToken)
                .ConfigureAwait(false);

            foreach (WorkClaim renewed in heartbeat.Renewed)
            {
                renewing[renewed].Renewed(sentAt);
            }

            foreach (WorkClaim refused in heartbeat.Refused)
            {
                renewing[refused].LoseLease();
            }
        }
        finally
        {
            // Also when the heartbeat failed: a lease that is not renewed counts as lost once its time has passed.
            DateTimeOffset now = _worker.Client.TimeProvider.GetUtcNow();

            foreach (WorkAttempt attempt in renewing.Values)
            {
                if (attempt.Renewing && LeasePolicy.IsLost(now, attempt.RenewalSentAt, _worker.LeaseDuration))
                {
                    attempt.LoseLease();
                }
            }
        }
    }
}
