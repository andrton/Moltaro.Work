using System.Data.Common;

namespace Moltaro.Work.Measurements.Counting;

// Count transaction requests sent by the driver separately from the store commands.
// The handler's transaction begins through the store and commits on a successful fenced write.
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

    public Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        return _store.CheckDatabaseAsync(cancellationToken);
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

    public Task<WorkClaimResult> ClaimAsync(WorkQueue queue, int count, TimeSpan lease, CancellationToken cancellationToken)
    {
        return _store.ClaimAsync(queue, count, lease, cancellationToken);
    }

    // A heartbeat of no claims returns at once, without a transaction.
    public Task<WorkHeartbeatResult> HeartbeatAsync(IReadOnlyList<WorkClaim> claims, TimeSpan lease, CancellationToken cancellationToken)
    {
        return _store.HeartbeatAsync(claims, lease, cancellationToken);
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
    public Task<WorkOutcomeResult> WriteOutcomesAsync(IReadOnlyList<WorkOutcome> outcomes, CancellationToken cancellationToken)
    {
        return _store.WriteOutcomesAsync(outcomes, cancellationToken);
    }

    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        return _store.RequeueAsync(queue, itemId, cancellationToken);
    }

    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        return _store.GetNextDueAsync(queue, cancellationToken);
    }

    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        return _store.DeleteExpiredAsync(queue, count, cancellationToken);
    }

    public Task<IReadOnlyList<WorkDeadReport>> TakeReportsAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return _store.TakeReportsAsync(queue, count, lease, cancellationToken);
    }

    public Task<bool> CompleteReportAsync(WorkDeadReport report, CancellationToken cancellationToken)
    {
        return _store.CompleteReportAsync(report, cancellationToken);
    }

    private void CountFencedWrite(DbTransaction? transaction, bool applied)
    {
        if (transaction is not null && applied)
        {
            _commits.Add();
        }
    }
}
