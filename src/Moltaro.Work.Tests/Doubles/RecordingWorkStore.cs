using System.Data.Common;

namespace Moltaro.Work.Tests.Doubles;

// The provider of the tests that reach no operation of the store but the enqueue and the requeue: it records its
// enqueues and answers each with EnqueueResult, or throws EnqueueException by the call; it records its batch enqueues
// and answers each request of one as added, its id its position plus one, or returns EnqueueManyResult when that is
// set, or throws EnqueueException by the call; and it records its requeues and answers each with RequeueResult. Every
// other operation throws, because none of those tests reaches one; the tests of a running worker use HandOutWorkStore.
internal sealed class RecordingWorkStore : IWorkStore
{
    public List<EnqueueCall> EnqueueCalls { get; } = [];

    // The queue and the item id of each requeue, as the store received them.
    public List<(WorkQueue Queue, long ItemId)> RequeueCalls { get; } = [];

    // The task every requeue returns: a status, or a task that the test completes later.
    public Task<WorkRequeueStatusEnum> RequeueResult { get; set; } = Task.FromResult(WorkRequeueStatusEnum.Requeued);

    // The task every enqueue returns: a result, or a faulted or cancelled task.
    public Task<WorkEnqueueResult> EnqueueResult { get; set; } =
        Task.FromResult(new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, 1));

    // When set, what every enqueue and every batch enqueue throws by the call, after recording it, instead of returning
    // a task.
    public Exception? EnqueueException { get; set; }

    public List<EnqueueManyCall> EnqueueManyCalls { get; } = [];

    // When set, the task every batch enqueue returns instead of its answer: a faulted or cancelled task.
    public Task<IReadOnlyList<WorkEnqueueResult>>? EnqueueManyResult { get; set; }

    public Task<WorkEnqueueResult> EnqueueAsync(
        DbTransaction transaction,
        WorkQueue queue,
        string? key,
        string? scope,
        string? payload,
        TimeSpan? delay,
        CancellationToken cancellationToken)
    {
        EnqueueCalls.Add(new EnqueueCall(transaction, queue, key, scope, payload, delay, cancellationToken));

        if (EnqueueException is not null)
        {
            throw EnqueueException;
        }

        return EnqueueResult;
    }

    public Task<IReadOnlyList<WorkEnqueueResult>> EnqueueManyAsync(
        DbTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        EnqueueManyCalls.Add(new EnqueueManyCall(transaction, requests, cancellationToken));

        if (EnqueueException is not null)
        {
            throw EnqueueException;
        }

        if (EnqueueManyResult is not null)
        {
            return EnqueueManyResult;
        }

        WorkEnqueueResult[] results =
        [
            .. requests.Select((_, position) => new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, position + 1)),
        ];

        return Task.FromResult<IReadOnlyList<WorkEnqueueResult>>(results);
    }

    public Task ApplySchemaAsync(CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<WorkClaimResult> ClaimAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<WorkHeartbeatResult> HeartbeatAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<bool> CompleteAsync(DbTransaction? transaction, WorkClaim claim, CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<bool> RetryAsync(
        DbTransaction? transaction,
        WorkClaim claim,
        TimeSpan delay,
        string reason,
        CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<bool> GiveUpAsync(DbTransaction? transaction, WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<bool> ReleaseAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<IReadOnlyList<bool>> WriteOutcomesAsync(IReadOnlyList<WorkOutcome> outcomes, CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        RequeueCalls.Add((queue, itemId));

        return RequeueResult;
    }

    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<IReadOnlyList<WorkDeadReport>> TakeReportsAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    public Task<bool> CompleteReportAsync(WorkDeadReport report, CancellationToken cancellationToken)
    {
        throw NotExpected();
    }

    private static InvalidOperationException NotExpected()
    {
        return new InvalidOperationException("No test reaches this operation of the store.");
    }
}
