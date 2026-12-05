using System.Data.Common;

namespace Moltaro.Work.TestSupport.Doubles;

// The provider of the tests that need no database: the tests of the worker in the core and of the hosting package. It
// records the transactions of its enqueues and the reasons of its retries and give-ups, and hands out the claims a test
// gave it, each once; every fenced write succeeds, every heartbeat renews, nothing falls due later, and no report of a
// dead item is pending. A test changes
// that with the properties below, each standing for what a real database does: ClaimException, CompleteException and
// HeartbeatException make that operation fail, as on an unreachable database; RefusesWrites refuses every fenced write,
// as for a holder whose lease was reclaimed; Lock has every heartbeat neither renew nor refuse the claims of one item,
// as when another transaction locks its row; HangNextHeartbeat has the next heartbeat wait until its token is
// cancelled, as one that waits for a connection or a lock.
public sealed class HandOutWorkStore : IWorkStore
{
    // Guards _claims, _enqueues and _reasons, which the lanes of a worker and the test reach at once.
    private readonly Lock _lock = new();

    private readonly Queue<WorkClaim> _claims = new();

    private readonly List<DbTransaction> _enqueues = [];

    private readonly List<string> _reasons = [];

    // The items whose rows another transaction locks, which every heartbeat skips.
    private readonly HashSet<long> _locked = [];

    // Whether the next heartbeat hangs, which that heartbeat's call consumes.
    private bool _hangsNext;

    // Changed only by Interlocked, from the lanes of a worker.
    private int _completions;

    public Exception? ClaimException { get; set; }

    public Exception? CompleteException { get; set; }

    public Exception? HeartbeatException { get; set; }

    public bool RefusesWrites { get; set; }

    // The transactions of the enqueues so far, in order.
    public IReadOnlyList<DbTransaction> Enqueues
    {
        get
        {
            lock (_lock)
            {
                return [.. _enqueues];
            }
        }
    }

    // The reasons of the retries and give-ups asked for so far, in order.
    public IReadOnlyList<string> Reasons
    {
        get
        {
            lock (_lock)
            {
                return [.. _reasons];
            }
        }
    }

    // The completions asked for so far, also those that failed or were refused.
    public int Completions => Volatile.Read(ref _completions);

    // The next heartbeat waits until its token is cancelled; the call of that heartbeat consumes it, so that a test that
    // asks for it before the heartbeat starts cannot take it back too early.
    public void HangNextHeartbeat()
    {
        lock (_lock)
        {
            _hangsNext = true;
        }
    }

    // From now on every heartbeat neither renews nor refuses the claims of the item with id itemId.
    public void Lock(long itemId)
    {
        lock (_lock)
        {
            _locked.Add(itemId);
        }
    }

    // Gives the next claims an item of queue with id itemId, at its first attempt.
    public void HandOut(WorkQueue queue, long itemId)
    {
        var item = new WorkItem(queue, itemId, key: null, scope: null, payload: null, attempt: 1);

        lock (_lock)
        {
            _claims.Enqueue(new WorkClaim(item, fence: 1));
        }
    }

    public Task ApplySchemaAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task<WorkEnqueueResult> EnqueueAsync(
        DbTransaction transaction,
        WorkQueue queue,
        string? key,
        string? scope,
        string? payload,
        TimeSpan? delay,
        CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _enqueues.Add(transaction);

            return Task.FromResult(new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, _enqueues.Count));
        }
    }

    // More is claimable while claims are left to hand out, which a claim leaves only when it took its count.
    public Task<WorkClaimResult> ClaimAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        if (ClaimException is not null)
        {
            return Task.FromException<WorkClaimResult>(ClaimException);
        }

        var claims = new List<WorkClaim>();

        lock (_lock)
        {
            while (claims.Count < count && _claims.TryDequeue(out WorkClaim? claim))
            {
                claims.Add(claim);
            }

            return Task.FromResult(new WorkClaimResult(claims, MoreClaimable: _claims.Count > 0));
        }
    }

    public Task<WorkHeartbeatResult> HeartbeatAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        if (HeartbeatException is not null)
        {
            return Task.FromException<WorkHeartbeatResult>(HeartbeatException);
        }

        bool hangs;

        lock (_lock)
        {
            hangs = _hangsNext;
            _hangsNext = false;
        }

        if (hangs)
        {
            // A task that nothing completes: it ends only when its token is cancelled.
            return new TaskCompletionSource<WorkHeartbeatResult>().Task.WaitAsync(cancellationToken);
        }

        WorkHeartbeatResult result;

        if (RefusesWrites)
        {
            result = new WorkHeartbeatResult(Renewed: [], Refused: claims);
        }
        else
        {
            lock (_lock)
            {
                result = new WorkHeartbeatResult(Renewed: [.. claims.Where(claim => !_locked.Contains(claim.Item.Id))], Refused: []);
            }
        }

        return Task.FromResult(result);
    }

    public Task<bool> CompleteAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _completions);

        if (CompleteException is not null)
        {
            return Task.FromException<bool>(CompleteException);
        }

        return Task.FromResult(!RefusesWrites);
    }

    public Task<bool> RetryAsync(WorkClaim claim, TimeSpan delay, string reason, CancellationToken cancellationToken)
    {
        AddReason(reason);

        return Task.FromResult(!RefusesWrites);
    }

    public Task<bool> GiveUpAsync(WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        AddReason(reason);

        return Task.FromResult(!RefusesWrites);
    }

    public Task<bool> ReleaseAsync(WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken)
    {
        return Task.FromResult(!RefusesWrites);
    }

    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        return Task.FromResult(WorkRequeueStatusEnum.NotDead);
    }

    // Claimable at once while claims are left to hand out, each a waiting item due now; otherwise nothing is due.
    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            TimeSpan? untilClaimable = _claims.Count > 0 ? TimeSpan.Zero : null;

            return Task.FromResult(new WorkNextDue(
                untilClaimable,
                UntilExpired: null,
                UntilReport: null,
                Depth: _claims.Count,
                OldestDueAge: untilClaimable));
        }
    }

    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        return Task.FromResult(0);
    }

    public Task<IReadOnlyList<WorkDeadReport>> TakeReportsAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return Task.FromResult<IReadOnlyList<WorkDeadReport>>([]);
    }

    public Task<bool> CompleteReportAsync(WorkDeadReport report, CancellationToken cancellationToken)
    {
        return Task.FromResult(true);
    }

    private void AddReason(string reason)
    {
        lock (_lock)
        {
            _reasons.Add(reason);
        }
    }
}
