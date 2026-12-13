using Moltaro.Work.Policy;

namespace Moltaro.Work;

// The attempts and the reports of dead items on a worker's lanes, and the leases of the attempts' claims: one claim
// per attempt over a handler of one item, the claims of a batch over a batch handler. Every member runs on the worker's
// loop, or is awaited by it, so the loop alone reads and changes the lanes, and it owns the token sources of the
// attempts and the reports: each is disposed when it is taken out, never while a heartbeat may renew a lease of an
// attempt. A report takes a lane as an attempt does; it has no heartbeat.
internal sealed class WorkLanes
{
    private readonly WorkWorker _worker;

    private readonly CancellationToken _stoppingToken;

    // The task of each attempt on a lane, with its attempt. StartAttempt adds a task, and TakeEndedAttempt takes an
    // ended one out.
    private readonly Dictionary<Task<IReadOnlyList<WorkAttemptEndedEventArgs>>, WorkAttempt> _attempts = [];

    // The task of each report on a lane, with its report. StartReport adds a task, and TakeEndedReport takes an ended
    // one out.
    private readonly Dictionary<Task<Exception?>, WorkReport> _reports = [];

    // The first end among the tasks of _attempts and _reports, made again only when a task starts or an end is taken
    // out, so that a wait registers no continuation on every task each time; null while no lane is busy.
    private Task<Task>? _firstEnd;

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

    // The lanes that run neither an attempt nor a report.
    public int Free => _worker.Lanes - _attempts.Count - _reports.Count;

    // When the next heartbeat is due, by the client's clock; null while no attempt runs. It is HeartbeatInterval after
    // the earliest renewal of the leases of the running attempts, or after the last heartbeat when that began later, so
    // that an attempt claimed between heartbeats is renewed in time and a lease that a heartbeat skipped does not make
    // the next one due at once. After a failed heartbeat it is FailureDelay or HeartbeatInterval later, whichever is shorter, so that
    // with an interval below half of the lease the next try comes before the end of a lease it renews; after a heartbeat
    // that the end of a lease ended, it is at once.
    public DateTimeOffset? NextHeartbeatAt
    {
        get
        {
            if (_attempts.Count == 0)
            {
                return null;
            }

            if (_heartbeatRetryAt is { } retryAt)
            {
                return retryAt;
            }

            DateTimeOffset from = _attempts.Values.SelectMany(attempt => attempt.Leases).Min(lease => lease.RenewalSentAt);

            if (_lastHeartbeatAt > from)
            {
                from = _lastHeartbeatAt.Value;
            }

            return from + _worker.HeartbeatInterval;
        }
    }

    // Starts an attempt of the claims, one claim or the claims of a batch, on a free lane; claimSentAt is when their claim
    // was sent, by the client's clock. The attempt runs on the thread pool, so that no handler runs on the worker's loop.
    public void StartAttempt(IReadOnlyList<WorkClaim> claims, DateTimeOffset claimSentAt)
    {
        var attempt = new WorkAttempt(_worker, claims, claimSentAt, _stoppingToken);

        _attempts.Add(Task.Run(attempt.RunAsync), attempt);
        _firstEnd = FirstEnd();
    }

    // Starts the report of a dead item on a free lane; takeSentAt is when its take was sent, and takenAt when the take
    // had returned, by the client's clock. The report runs on the thread pool, so that no handler runs on the worker's
    // loop.
    public void StartReport(WorkDeadReport report, DateTimeOffset takeSentAt, DateTimeOffset takenAt)
    {
        var running = new WorkReport(_worker, report, takeSentAt, takenAt, _stoppingToken);

        _reports.Add(Task.Run(running.RunAsync), running);
        _firstEnd = FirstEnd();
    }

    // Completes when an attempt or a report has ended, as its RunAsync completed; TakeEndedAttempt or TakeEndedReport
    // then takes it out, as ReportEnded tells. Null while no lane is busy. It changes nothing of the lanes.
    public Task? Ended => _firstEnd;

    // Once Ended completed, whether the task that ended is a report's.
    public bool ReportEnded => _firstEnd!.Result is Task<Exception?>;

    // Once Ended completed with an attempt's task, takes that attempt out of the lanes, its lane free again, disposes
    // it, and returns its task for the loop to report. A task that ended cancelled, as when the store's write threw
    // OperationCanceledException without a cancellation of its own, has nothing written to report.
    public Task<IReadOnlyList<WorkAttemptEndedEventArgs>> TakeEndedAttempt(out WorkOutcomeResult? outcomes)
    {
        var ended = (Task<IReadOnlyList<WorkAttemptEndedEventArgs>>)_firstEnd!.Result;

        _attempts.Remove(ended, out WorkAttempt? attempt);
        outcomes = ended.IsCompletedSuccessfully ? attempt!.Outcomes : null;
        attempt!.Dispose();
        _firstEnd = FirstEnd();

        if (_attempts.Count == 0)
        {
            _heartbeatRetryAt = null;
            _heartbeatCutAt = null;
        }

        return ended;
    }

    // Once Ended completed with a report's task, takes that report out of the lanes, its lane free again, disposes it,
    // and returns it with its task for the loop to report.
    public (WorkReport Report, Task<Exception?> Run) TakeEndedReport()
    {
        var ended = (Task<Exception?>)_firstEnd!.Result;

        _reports.Remove(ended, out WorkReport? report);
        report!.Dispose();
        _firstEnd = FirstEnd();

        return (report, ended);
    }

    // One HeartbeatAsync for the leases still renewed, of every attempt before its timeout, which leaves out each lease
    // whose end LeasePolicy gives as reached; ends at once each lease whose claim the fence refused, through its
    // attempt; one neither renewed nor refused keeps its last renewal, and its token source cancels its handler at the
    // lease's end. The heartbeat ends at the earliest end of a lease it renews, so that one that waits for a connection or
    // a lock does not hold the loop past it; that end is no failure, and the next heartbeat goes at once, without the
    // lease that ended. The store's exception propagates.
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
        Dictionary<WorkClaim, (WorkAttempt Attempt, WorkLease Lease)> renewing = _attempts.Values
            .Where(attempt => !attempt.TimedOut)
            .SelectMany(attempt => attempt.Leases.Select(lease => (Attempt: attempt, Lease: lease)))
            .Where(held => !held.Lease.Ended && LeasePolicy.GetLeaseEnd(held.Lease.RenewalSentAt, _worker.LeaseDuration) > endedBy)
            .ToDictionary(held => held.Lease.Claim);

        if (renewing.Count == 0)
        {
            return;
        }

        DateTimeOffset leaseEnd = renewing.Values.Min(held => LeasePolicy.GetLeaseEnd(held.Lease.RenewalSentAt, _worker.LeaseDuration));
        using var expiry = new CancellationTokenSource(TimerDelay.Until(leaseEnd, sentAt), clock);
        using var heartbeatToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);

        try
        {
            WorkHeartbeatResult heartbeat = await _worker.Client.Store
                .HeartbeatAsync([.. renewing.Keys], _worker.LeaseDuration, heartbeatToken.Token)
                .ConfigureAwait(false);

            foreach (WorkClaim renewed in heartbeat.Renewed)
            {
                renewing[renewed].Lease.Renewed(sentAt);
            }

            foreach (WorkClaim refused in heartbeat.Refused)
            {
                (WorkAttempt attempt, WorkLease lease) = renewing[refused];
                attempt.Refuse(lease);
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

    // The first end among the tasks of the attempts and the reports; null while no lane is busy.
    private Task<Task>? FirstEnd()
    {
        if (_attempts.Count + _reports.Count == 0)
        {
            return null;
        }

        return Task.WhenAny(_attempts.Keys.Concat<Task>(_reports.Keys));
    }
}
