using System.Data.Common;

namespace Moltaro.Work.Measurements.Counting;

// A store that hands each operation to the provider's and counts the begins and commits that the operation costs, as
// docs/storage.md, "Statements", states them: an operation in a transaction of the store's own begins and commits one;
// BeginTransactionAsync begins one, which the worker commits once the outcome's fenced write in it applied; that write
// and an enqueue, which run in a transaction they are given, cost neither. CheckDatabaseAsync, which that section puts
// aside, runs in one transaction of the store's own in each provider, once at a worker's start. An operation is
// counted once it succeeded, so one that failed or was cancelled, as at the worker's stop, counts for neither.
internal sealed class CountingWorkStore : IWorkStore
{
    private readonly IWorkStore _store;

    private readonly Counter _begins;

    private readonly Counter _commits;

    public CountingWorkStore(IWorkStore store, Counter begins, Counter commits)
    {
        _store = store;
        _begins = begins;
        _commits = commits;
    }

    // A worker never applies the schema, so its transactions are not counted.
    public Task ApplySchemaAsync(CancellationToken cancellationToken)
    {
        return _store.ApplySchemaAsync(cancellationToken);
    }

    public async Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        await _store.CheckDatabaseAsync(cancellationToken);
        CountOwnTransaction();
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
        return _store.EnqueueAsync(transaction, queue, key, scope, payload, delay, cancellationToken);
    }

    // As a single enqueue, a batch enqueue runs in the caller's transaction, so it counts nothing.
    public Task<IReadOnlyList<WorkEnqueueResult>> EnqueueManyAsync(
        DbTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        return _store.EnqueueManyAsync(transaction, requests, cancellationToken);
    }

    public async Task<WorkClaimResult> ClaimAsync(WorkQueue queue, int count, TimeSpan lease, CancellationToken cancellationToken)
    {
        WorkClaimResult claimed = await _store.ClaimAsync(queue, count, lease, cancellationToken);
        CountOwnTransaction();

        return claimed;
    }

    // A heartbeat of no claims returns at once, without a transaction.
    public async Task<WorkHeartbeatResult> HeartbeatAsync(IReadOnlyList<WorkClaim> claims, TimeSpan lease, CancellationToken cancellationToken)
    {
        WorkHeartbeatResult result = await _store.HeartbeatAsync(claims, lease, cancellationToken);

        if (claims.Count > 0)
        {
            CountOwnTransaction();
        }

        return result;
    }

    public async Task<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        DbTransaction transaction = await _store.BeginTransactionAsync(cancellationToken);
        _begins.Add();

        return transaction;
    }

    public async Task<bool> CompleteAsync(DbTransaction? transaction, WorkClaim claim, CancellationToken cancellationToken)
    {
        bool applied = await _store.CompleteAsync(transaction, claim, cancellationToken);
        CountFencedWrite(transaction, applied);

        return applied;
    }

    public async Task<bool> RetryAsync(
        DbTransaction? transaction,
        WorkClaim claim,
        TimeSpan delay,
        string reason,
        CancellationToken cancellationToken)
    {
        bool applied = await _store.RetryAsync(transaction, claim, delay, reason, cancellationToken);
        CountFencedWrite(transaction, applied);

        return applied;
    }

    public async Task<bool> GiveUpAsync(DbTransaction? transaction, WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        bool applied = await _store.GiveUpAsync(transaction, claim, reason, cancellationToken);
        CountFencedWrite(transaction, applied);

        return applied;
    }

    public async Task<bool> ReleaseAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken)
    {
        bool applied = await _store.ReleaseAsync(transaction, claim, delay, cancellationToken);
        CountFencedWrite(transaction, applied);

        return applied;
    }

    // One command in a transaction of the store's own, whatever the number of outcomes.
    public async Task<IReadOnlyList<bool>> WriteOutcomesAsync(IReadOnlyList<WorkOutcome> outcomes, CancellationToken cancellationToken)
    {
        IReadOnlyList<bool> written = await _store.WriteOutcomesAsync(outcomes, cancellationToken);
        CountOwnTransaction();

        return written;
    }

    public async Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        WorkRequeueStatusEnum status = await _store.RequeueAsync(queue, itemId, cancellationToken);
        CountOwnTransaction();

        return status;
    }

    public async Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        WorkNextDue next = await _store.GetNextDueAsync(queue, cancellationToken);
        CountOwnTransaction();

        return next;
    }

    public async Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        int deleted = await _store.DeleteExpiredAsync(queue, count, cancellationToken);
        CountOwnTransaction();

        return deleted;
    }

    public async Task<IReadOnlyList<WorkDeadReport>> TakeReportsAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<WorkDeadReport> taken = await _store.TakeReportsAsync(queue, count, lease, cancellationToken);
        CountOwnTransaction();

        return taken;
    }

    public async Task<bool> CompleteReportAsync(WorkDeadReport report, CancellationToken cancellationToken)
    {
        bool completed = await _store.CompleteReportAsync(report, cancellationToken);
        CountOwnTransaction();

        return completed;
    }

    private void CountOwnTransaction()
    {
        _begins.Add();
        _commits.Add();
    }

    // Given no transaction, the write runs in one of the store's own. Given the worker's, it costs neither, and the
    // worker commits that transaction after a write that applied, and rolls it back after one that was refused.
    private void CountFencedWrite(DbTransaction? transaction, bool applied)
    {
        if (transaction is null)
        {
            CountOwnTransaction();
        }
        else if (applied)
        {
            _commits.Add();
        }
    }
}
