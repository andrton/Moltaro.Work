using Moltaro.Work.Policy;

namespace Moltaro.Work;

// The attempts on a worker's lanes and their leases. Every member runs on the worker's loop, or is awaited by it, so the
// loop alone reads and changes the lanes, and it owns the attempts' token sources: an attempt is disposed when it is
// taken out, never while a heartbeat may renew it.
internal sealed class WorkLanes
{
    private readonly WorkWorker _worker;

    private readonly CancellationToken _stoppingToken;

    // The run of each attempt on a lane, with its attempt. Start adds a run, and TakeEnded takes an ended one out.
    private readonly Dictionary<Task<WorkAttemptEndedEventArgs>, WorkAttempt> _running = [];

    // The first end among the runs of _running, made again only when an attempt starts or an end is taken out, so that
    // a wait registers no continuation on every run each time; null while no attempt runs.
    private Task<Task<WorkAttemptEndedEventArgs>>? _firstEnd;

    // When the last heartbeat began, by the client's clock, whether it sent a statement or not; null before the first.
    private DateTimeOffset? _lastHeartbeatAt;

    // When the next heartbeat goes after one that did not renew: after a failure, or at once after one that the end of
    // a lease ended; null otherwise, and once no attempt runs.
    private DateTimeOffset? _heartbeatRetryAt;

    // The deadline of a heartbeat that the end of a lease ended: the next heartbeat leaves out every lease that ends at
    // or before it, also when a timer fired early and that lease has not ended yet by the clock; null otherwise.
    private DateTimeOffset? _heartbeatCutAt;

    public WorkLanes(WorkWorker worker, CancellationToken stoppingToken)
    {
        _worker = worker;
        _stoppingToken = stoppingToken;
    }

    // The lanes that run no attempt.
    public int Free => _worker.Lanes - _running.Count;

    // When the next heartbeat is due, by the client's clock; null while no attempt runs. It is HeartbeatInterval after
    // the earliest renewal of the running attempts, or after the last heartbeat when that began later, so that an
    // attempt claimed between heartbeats is renewed in time and one that a heartbeat skipped does not make the next one
    // due at once. After a failed heartbeat it is FailureDelay or HeartbeatInterval later, whichever is shorter, so that
    // with an interval below half of the lease the next try comes before the end of a lease it renews; after a heartbeat
    // that the end of a lease ended, it is at once.
    public DateTimeOffset? NextHeartbeatAt
    {
        get
        {
            if (_running.Count == 0)
            {
                return null;
            }

            if (_heartbeatRetryAt is { } retryAt)
            {
                return retryAt;
            }

            DateTimeOffset from = _running.Values.Min(attempt => attempt.RenewalSentAt);

            if (_lastHeartbeatAt > from)
            {
                from = _lastHeartbeatAt.Value;
            }

            return from + _worker.HeartbeatInterval;
        }
    }

    // Starts an attempt of the claim on a free lane; claimSentAt is when the claim was sent, by the client's clock. The
    // attempt runs on the thread pool, so that no handler runs on the worker's loop.
    public void Start(WorkClaim claim, DateTimeOffset claimSentAt)
    {
        var attempt = new WorkAttempt(_worker, claim, claimSentAt, _stoppingToken);

        _running.Add(Task.Run(attempt.RunAsync), attempt);
        _firstEnd = Task.WhenAny(_running.Keys);
    }

    // Completes when an attempt has ended, as its RunAsync completed; TakeEnded then takes it out. Null while no attempt
    // runs. It changes nothing of the lanes.
    public Task? Ended => _firstEnd;

    // Once Ended completed, takes the attempt whose run ended out of the lanes, its lane free again, disposes it, and
    // returns that run for the loop to report. A run that ended cancelled, as when the store's write threw
    // OperationCanceledException without a cancellation of its own, has nothing written to report.
    public Task<WorkAttemptEndedEventArgs> TakeEnded()
    {
        Task<WorkAttemptEndedEventArgs> ended = _firstEnd!.Result;

        _running.Remove(ended, out WorkAttempt? attempt);
        attempt!.Dispose();
        _firstEnd = _running.Count > 0 ? Task.WhenAny(_running.Keys) : null;

        if (_running.Count == 0)
        {
            _heartbeatRetryAt = null;
            _heartbeatCutAt = null;
        }

        return ended;
    }

    // One HeartbeatAsync for the attempts still renewed, which leaves out each lease whose end LeasePolicy gives as
    // reached; ends the lease of each that the fence refused; one neither renewed nor refused keeps its last renewal, and
    // its lease's token source cancels its handler at the lease's end. The heartbeat ends at the earliest end of a lease
    // it renews, so that one that waits for a connection or a lock does not hold the loop past it; that end is no
    // failure, and the next heartbeat goes at once, without the lease that ended. The store's exception propagates.
    public async Task HeartbeatAsync(CancellationToken cancellationToken)
    {
        TimeProvider clock = _worker.Client.TimeProvider;
        DateTimeOffset sentAt = clock.GetUtcNow();
        _lastHeartbeatAt = sentAt;
        _heartbeatRetryAt = null;

        // A lease that has ended is renewed no more, also before its token source has fired, and neither is one that ends
        // at or before the deadline of a heartbeat that the end of a lease ended. The heartbeat reports objects of the
        // claims it was given, which a claim's own equality, by reference, finds.
        DateTimeOffset endedBy = _heartbeatCutAt > sentAt ? _heartbeatCutAt.Value : sentAt;
        _heartbeatCutAt = null;
        Dictionary<WorkClaim, WorkAttempt> renewing = _running.Values
            .Where(attempt => attempt.Renewing && LeasePolicy.GetLeaseEnd(attempt.RenewalSentAt, _worker.LeaseDuration) > endedBy)
            .ToDictionary(attempt => attempt.Claim);

        if (renewing.Count == 0)
        {
            return;
        }

        DateTimeOffset leaseEnd = renewing.Values.Min(attempt => LeasePolicy.GetLeaseEnd(attempt.RenewalSentAt, _worker.LeaseDuration));
        using var expiry = new CancellationTokenSource(TimerDelay.Until(leaseEnd, sentAt), clock);
        using var heartbeatToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);

        try
        {
            WorkHeartbeatResult heartbeat = await _worker.Client.Store
                .HeartbeatAsync([.. renewing.Keys], _worker.LeaseDuration, heartbeatToken.Token)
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
        catch (OperationCanceledException) when (expiry.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _heartbeatRetryAt = clock.GetUtcNow();
            _heartbeatCutAt = leaseEnd;
        }
        catch (Exception)
        {
            TimeSpan delay = _worker.FailureDelay < _worker.HeartbeatInterval ? _worker.FailureDelay : _worker.HeartbeatInterval;
            _heartbeatRetryAt = clock.GetUtcNow() + delay;

            throw;
        }
    }
}
