using System.Data.Common;

namespace Moltaro.Work.TestSupport.Probes;

// A store of the shape that 0.3 allowed: it hands every operation to the provider's store, and builds the WorkNextDue of
// its look anew with an object initializer, as a class written against 0.3 may, naming the five values that 0.3 had.
// It compiles against 0.4 unchanged and leaves DeadItems at its default.
public sealed class UnfilledDeadItemsWorkStore : IWorkStore
{
    private readonly IWorkStore _store;

    public UnfilledDeadItemsWorkStore(IWorkStore store)
    {
        _store = store;
    }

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

    public Task<WorkClaimResult> ClaimAsync(WorkQueue queue, int count, TimeSpan lease, CancellationToken cancellationToken)
    {
        return _store.ClaimAsync(queue, count, lease, cancellationToken);
    }

    public Task<WorkHeartbeatResult> HeartbeatAsync(IReadOnlyList<WorkClaim> claims, TimeSpan lease, CancellationToken cancellationToken)
    {
        return _store.HeartbeatAsync(claims, lease, cancellationToken);
    }

    public Task<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        return _store.BeginTransactionAsync(cancellationToken);
    }

    public Task<bool> CompleteAsync(DbTransaction? transaction, WorkClaim claim, CancellationToken cancellationToken)
    {
        return _store.CompleteAsync(transaction, claim, cancellationToken);
    }

    public Task<bool> RetryAsync(
        DbTransaction? transaction,
        WorkClaim claim,
        TimeSpan delay,
        string reason,
        CancellationToken cancellationToken)
    {
        return _store.RetryAsync(transaction, claim, delay, reason, cancellationToken);
    }

    public Task<bool> GiveUpAsync(DbTransaction? transaction, WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        return _store.GiveUpAsync(transaction, claim, reason, cancellationToken);
    }

    public Task<bool> ReleaseAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken)
    {
        return _store.ReleaseAsync(transaction, claim, delay, cancellationToken);
    }

    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        return _store.RequeueAsync(queue, itemId, cancellationToken);
    }

    public async Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        WorkNextDue next = await _store.GetNextDueAsync(queue, cancellationToken);

        return new WorkNextDue
        {
            UntilClaimable = next.UntilClaimable,
            UntilExpired = next.UntilExpired,
            UntilReport = next.UntilReport,
            Depth = next.Depth,
            OldestDueAge = next.OldestDueAge,
        };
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
}
