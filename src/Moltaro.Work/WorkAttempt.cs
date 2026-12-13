using System.Data.Common;
using System.Diagnostics;
using Moltaro.Work.Policy;

namespace Moltaro.Work;

// The claims that one lane runs at once, each with its lease: over a handler of one item, the attempt of one claim, in
// a queue whose HandleInTransaction is on with a transaction of the attempt, in which the outcome of its result is
// written and committed; over a batch handler, the claims of one batch, run as one call, whose outcomes are written in
// one command. The handler's token is cancelled by the stop, the attempt's timeout and the end of any lease of the
// attempt; then each claim's outcome is written with its fence, as AttemptPolicy decides it.
//
// Its members but RunAsync run on the worker's loop; RunAsync runs on the thread pool. The timeout and the leases are
// token sources on the client's clock, so that neither waits for the loop: the handler's token is cancelled at the end
// of a lease, whatever the loop is doing. The loop owns the sources: WorkLanes disposes the attempt when it takes it
// out, so that no renewal meets a disposed source, and RunAsync disposes none of them.
internal sealed class WorkAttempt : IDisposable
{
    private readonly WorkWorker _worker;

    private readonly CancellationToken _stoppingToken;

    // Cancelled at the attempt's timeout, which counts from the start of the attempt on its lane, where its handler
    // starts at once.
    private readonly CancellationTokenSource _timeout;

    // The token of the handler, which links the stop, the timeout and every lease of the attempt.
    private readonly CancellationTokenSource _handlerToken;

    // Whether a heartbeat refused a claim of the attempt before its timeout. The loop sets it before it ends that claim's
    // lease, so that RunAsync, which reads it once the handler returned, sees it whenever the end of that lease cancelled
    // the handler.
    private volatile bool _refusedBeforeTimeout;

    public WorkAttempt(WorkWorker worker, IReadOnlyList<WorkClaim> claims, DateTimeOffset claimSentAt, CancellationToken stoppingToken)
    {
        _worker = worker;
        _stoppingToken = stoppingToken;
        _timeout = new CancellationTokenSource(worker.AttemptTimeout, worker.Client.TimeProvider);
        Leases = [.. claims.Select(claim => new WorkLease(worker, claim, claimSentAt))];
        _handlerToken = CancellationTokenSource.CreateLinkedTokenSource(
            [stoppingToken, _timeout.Token, .. Leases.Select(lease => lease.Token)]);
    }

    // The lease of each claim, in the order of the claims.
    public IReadOnlyList<WorkLease> Leases { get; }

    // Read by the worker only after the task completes. One deadline covers the whole batch.
    public WorkOutcomeResult? Outcomes { get; private set; }

    // Whether the timeout came, after which no lease of the attempt is renewed.
    public bool TimedOut => _timeout.IsCancellationRequested;

    // The lease of the attempt of one item.
    private WorkLease Lease => Leases[0];

    // A heartbeat refused the lease's claim: the lease ends at once, which cancels the handler's token. A refusal before
    // the timeout makes the worker release the attempt's other claims, as AttemptPolicy.IsReleasing says.
    public void Refuse(WorkLease lease)
    {
        if (!TimedOut)
        {
            _refusedBeforeTimeout = true;
        }

        lease.Lose();
    }

    // The arguments of AttemptEnded for each claim, in the order of the claims, once the outcomes were written or
    // refused, and the attempt's transaction committed or rolled back; faulted with the store's exception when a write
    // in a transaction of the store's own, the outcome command of a batch or the commit of the attempt's transaction
    // failed. Every attempt of one item writes once in a transaction of the store's own, unless the outcome of its result
    // was written in its transaction; a batch writes once, in its outcome command. A write does not take the stop's
    // token, nor does a commit: after the stop each outcome is written once.
    public async Task<IReadOnlyList<WorkAttemptEndedEventArgs>> RunAsync()
    {
        if (_worker.BatchHandler is not null)
        {
            return await RunBatchAsync().ConfigureAwait(false);
        }

        return [await RunOneAsync().ConfigureAwait(false)];
    }

    // Its token sources, and with them the timers of the timeout and the leases.
    public void Dispose()
    {
        _handlerToken.Dispose();

        foreach (WorkLease lease in Leases)
        {
            lease.Dispose();
        }

        _timeout.Dispose();
    }

    // The attempt of one item, over the handler of one item.
    private async Task<WorkAttemptEndedEventArgs> RunOneAsync()
    {
        WorkItem item = Lease.Claim.Item;
        WorkQueue queue = _worker.Queue;

        if (AttemptPolicy.IsBeyondLimit(item.Attempt, queue.AttemptLimit))
        {
            var beyond = new WorkOutcome(Lease.Claim, WorkOutcomeKindEnum.GiveUp, Reason: BeyondLimitReason(item));
            bool givenUp = await WriteOneAsync(transaction: null, beyond).ConfigureAwait(false);

            return Ended(AttemptWriteEnum.GiveUp, beyond, failure: null, givenUp);
        }

        WorkTransaction? transaction = null;
        WorkHandlerResult? result = null;
        Exception? failure = null;

        if (queue.HandleInTransaction)
        {
            try
            {
                DbTransaction begun = await _worker.Client.Store.BeginTransactionAsync(_handlerToken.Token).ConfigureAwait(false);
                transaction = _worker.Client.Join(begun);
            }
            catch (Exception exception)
            {
                failure = AttemptFailure(exception);
            }
        }

        if (failure is null)
        {
            // The handler gets a copy of the item with the attempt's transaction; the claim keeps the provider's item,
            // which AttemptEnded carries.
            WorkItem handled = transaction is null
                ? item
                : new WorkItem(item.Queue, item.Id, item.Key, item.Scope, item.Payload, item.Attempt, transaction);

            (result, failure) = await HandleAsync(handled).ConfigureAwait(false);
        }

        bool enqueueFailed = transaction?.EnqueueFailure is not null;

        if (AttemptPolicy.WritesInHandlerTransaction(queue.HandleInTransaction, result is not null, enqueueFailed))
        {
            return await WriteAndCommitAsync(transaction!, result!).ConfigureAwait(false);
        }

        if (transaction is not null)
        {
            // Disposed before the write in a transaction of the store's own, so that the write never waits for a lock
            // of the attempt's transaction, such as the item's row after an enqueue of its own key.
            await EndTransactionAsync(transaction).ConfigureAwait(false);

            if (enqueueFailed && result is not null)
            {
                failure = new InvalidOperationException(
                    "An enqueue in the handler's transaction failed, so the transaction was rolled back.",
                    transaction.EnqueueFailure);
                result = null;
            }
        }

        return await WriteAsync(transaction: null, result, failure).ConfigureAwait(false);
    }

    // The attempts of a batch: the claims beyond the attempt limit are given up without the handler, which is called
    // once for the other claims, unless there is none; then the outcome of every claim, those beyond the limit included,
    // is written in one command, in the order of the claims. A failure of the call fails each item it got: what the
    // handler threw, or a list of results that does not fit its items. The stop and a refusal before the timeout, read
    // once the call returned, decide for every claim alike, and each claim's own lease decides for that claim.
    private async Task<IReadOnlyList<WorkAttemptEndedEventArgs>> RunBatchAsync()
    {
        WorkQueue queue = _worker.Queue;
        WorkItem[] items =
        [
            .. Leases
                .Select(lease => lease.Claim.Item)
                .Where(item => !AttemptPolicy.IsBeyondLimit(item.Attempt, queue.AttemptLimit)),
        ];
        WorkHandlerResult[]? results = null;
        Exception? failure = null;

        if (items.Length > 0)
        {
            (results, failure) = await HandleBatchAsync(items).ConfigureAwait(false);
        }

        bool stopping = _stoppingToken.IsCancellationRequested;
        bool refusedBeforeTimeout = _refusedBeforeTimeout;
        var writes = new AttemptWriteEnum[Leases.Count];
        var outcomes = new WorkOutcome[Leases.Count];
        var failures = new Exception?[Leases.Count];
        int handled = 0;

        for (int index = 0; index < Leases.Count; index++)
        {
            WorkLease lease = Leases[index];
            WorkItem item = lease.Claim.Item;

            if (AttemptPolicy.IsBeyondLimit(item.Attempt, queue.AttemptLimit))
            {
                writes[index] = AttemptWriteEnum.GiveUp;
                outcomes[index] = new WorkOutcome(lease.Claim, WorkOutcomeKindEnum.GiveUp, Reason: BeyondLimitReason(item));

                continue;
            }

            WorkHandlerResult? result = results?[handled];
            handled++;

            bool releasing = AttemptPolicy.IsReleasing(stopping, refusedBeforeTimeout, lease.Ended);
            writes[index] = AttemptPolicy.GetWrite(EndOf(result), item.Attempt, queue.AttemptLimit, releasing);
            outcomes[index] = OutcomeOf(writes[index], lease.Claim, result, failure);
            failures[index] = failure;
        }

        Outcomes = await _worker.Client.Store
            .WriteOutcomesAsync(outcomes, CancellationToken.None)
            .ConfigureAwait(false);

        var ended = new WorkAttemptEndedEventArgs[Leases.Count];

        for (int index = 0; index < Leases.Count; index++)
        {
            ended[index] = Ended(writes[index], outcomes[index], failures[index], Outcomes.Value.Written[index]);
        }

        return ended;
    }

    // The handler's result, or its failure: what it threw, or a null result.
    private async Task<(WorkHandlerResult? Result, Exception? Failure)> HandleAsync(WorkItem item)
    {
        Exception failure;

        try
        {
            WorkHandlerResult? result = await _worker.Handler!.HandleAsync(item, _handlerToken.Token).ConfigureAwait(false);

            if (result is not null)
            {
                return (result, null);
            }

            failure = new InvalidOperationException("The handler returned no result.");
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        return (null, AttemptFailure(failure));
    }

    // The batch handler's results, one per item in the order of the items, or the failure of the call: what it threw, or
    // a list of results that is null, of another length or with a null result. The results are copied, so that a list
    // that the handler changes later changes no outcome.
    private async Task<(WorkHandlerResult[]? Results, Exception? Failure)> HandleBatchAsync(WorkItem[] items)
    {
        Exception failure;

        try
        {
            IReadOnlyList<WorkHandlerResult>? returned = await _worker.BatchHandler!
                .HandleAsync(items, _handlerToken.Token)
                .ConfigureAwait(false);

            if (returned is null)
            {
                failure = new InvalidOperationException("The batch handler returned no list of results.");
            }
            else
            {
                WorkHandlerResult[] results = [.. returned];
                int missing = Array.FindIndex(results, result => result is null);

                if (results.Length != items.Length)
                {
                    failure = new InvalidOperationException(
                        $"The batch handler returned {results.Length} results for {items.Length} items: one result per item is needed.");
                }
                else if (missing >= 0)
                {
                    failure = new InvalidOperationException($"The batch handler returned no result for the item at index {missing}.");
                }
                else
                {
                    return (results, null);
                }
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        return (null, AttemptFailure(failure));
    }

    // A failure of the handler, or of the begin of its transaction, as the attempt records it: once the timeout has
    // come, as the timeout, with that failure as its inner exception.
    private Exception AttemptFailure(Exception failure)
    {
        if (_timeout.IsCancellationRequested)
        {
            return new TimeoutException($"The attempt ran longer than its AttemptTimeout of {_worker.AttemptTimeout}.", failure);
        }

        return failure;
    }

    // The outcome of the handler's result, written in the attempt's transaction as its last statement. Accepted, the
    // transaction is committed with the handler's writes, and then the queues that the handler enqueued into are woken;
    // refused by the fence, it is rolled back, and nothing is woken. A write that throws rolls the transaction back first
    // and is written as the attempt's failure in a transaction of the store's own. A commit that throws faults the run,
    // which leaves the item to its lease: whether the commit happened is not known, so nothing more is written or woken.
    private async Task<WorkAttemptEndedEventArgs> WriteAndCommitAsync(WorkTransaction transaction, WorkHandlerResult result)
    {
        WorkAttemptEndedEventArgs ended;

        try
        {
            ended = await WriteAsync(transaction.DbTransaction, result, failure: null).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await EndTransactionAsync(transaction).ConfigureAwait(false);

            return await WriteAsync(transaction: null, result: null, exception).ConfigureAwait(false);
        }

        if (ended.Outcome == WorkAttemptOutcomeEnum.Refused)
        {
            await EndTransactionAsync(transaction).ConfigureAwait(false);

            return ended;
        }

        try
        {
            await transaction.DbTransaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await EndTransactionAsync(transaction).ConfigureAwait(false);
        }

        // As after a requeue: without a token, so that the lane waits for the host's answer, which a connected client
        // bounds by its DeadPeerTimeout.
        try
        {
            await transaction.WakeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The outcome has committed, so the attempt ended as written; the workers' idle bound covers the wake.
        }

        return ended;
    }

    // Disposes the attempt's transaction, which rolls it back unless it committed, and then, in every case, the
    // connection kept at the join: Microsoft.Data.SqlClient and MySqlConnector clear the transaction's connection at its
    // commit.
    private static async Task EndTransactionAsync(WorkTransaction transaction)
    {
        try
        {
            await transaction.DbTransaction.DisposeAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // After the server ended the session, SqlClient's rollback can find the parser broken while the connection
            // still reads Open. Nothing of the transaction can commit: the connection is disposed at once, and no driver
            // commits a transaction when its connection closes or returns to its pool.
        }
        finally
        {
            await transaction.Connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The write of the handler's result or failure for the attempt of one item, as AttemptPolicy.GetWrite decides it, in
    // transaction, or in one of the store's own where it is null.
    private async Task<WorkAttemptEndedEventArgs> WriteAsync(DbTransaction? transaction, WorkHandlerResult? result, Exception? failure)
    {
        WorkQueue queue = _worker.Queue;
        bool releasing = AttemptPolicy.IsReleasing(_stoppingToken.IsCancellationRequested, _refusedBeforeTimeout, Lease.Ended);
        AttemptWriteEnum write = AttemptPolicy.GetWrite(EndOf(result), Lease.Claim.Item.Attempt, queue.AttemptLimit, releasing);
        WorkOutcome outcome = OutcomeOf(write, Lease.Claim, result, failure);

        bool written = await WriteOneAsync(transaction, outcome).ConfigureAwait(false);

        return Ended(write, outcome, failure, written);
    }

    // The single fenced write of the outcome, the write that IWorkStore.WriteOutcomesAsync makes of it in a batch.
    private async Task<bool> WriteOneAsync(DbTransaction? transaction, WorkOutcome outcome)
    {
        IWorkStore store = _worker.Client.Store;

        if (transaction is null)
        {
            Outcomes = await store.WriteOutcomesAsync([outcome], CancellationToken.None).ConfigureAwait(false);

            return Outcomes.Value.Written[0];
        }

        Task<bool> write = outcome.Kind switch
        {
            WorkOutcomeKindEnum.Complete => store.CompleteAsync(transaction, outcome.Claim, CancellationToken.None),
            WorkOutcomeKindEnum.Retry => store.RetryAsync(transaction, outcome.Claim, outcome.Delay, outcome.Reason!, CancellationToken.None),
            WorkOutcomeKindEnum.GiveUp => store.GiveUpAsync(transaction, outcome.Claim, outcome.Reason!, CancellationToken.None),
            WorkOutcomeKindEnum.Release => store.ReleaseAsync(transaction, outcome.Claim, outcome.Delay, CancellationToken.None),
            _ => throw new UnreachableException(),
        };

        return await write.ConfigureAwait(false);
    }

    // The outcome of the write for the claim: a retry's delay is the backoff of its attempt, counted from the database's
    // now, and its reason or a give-up's is ReasonOf's; a release has no delay, and a defer is a release with the
    // handler's delay, which writes no reason.
    private WorkOutcome OutcomeOf(AttemptWriteEnum write, WorkClaim claim, WorkHandlerResult? result, Exception? failure)
    {
        WorkQueue queue = _worker.Queue;

        return write switch
        {
            AttemptWriteEnum.Complete => new WorkOutcome(claim, WorkOutcomeKindEnum.Complete),
            AttemptWriteEnum.Retry => new WorkOutcome(
                claim,
                WorkOutcomeKindEnum.Retry,
                AttemptPolicy.GetRetryDelay(claim.Item.Attempt, queue.RetryDelay, queue.MaxRetryDelay),
                ReasonOf(result, failure)),
            AttemptWriteEnum.GiveUp => new WorkOutcome(claim, WorkOutcomeKindEnum.GiveUp, Reason: ReasonOf(result, failure)),
            AttemptWriteEnum.Release => new WorkOutcome(claim, WorkOutcomeKindEnum.Release),
            AttemptWriteEnum.Defer => new WorkOutcome(claim, WorkOutcomeKindEnum.Release, result!.Delay!.Value),
            _ => throw new UnreachableException(),
        };
    }

    // How the handler ended for one item: a failure, a null result, counts as a retry.
    private static AttemptEndEnum EndOf(WorkHandlerResult? result)
    {
        return result?.Kind switch
        {
            WorkHandlerResultEnum.Completed => AttemptEndEnum.Completed,
            WorkHandlerResultEnum.GiveUp => AttemptEndEnum.GiveUp,
            WorkHandlerResultEnum.Retry or null => AttemptEndEnum.Retry,
            WorkHandlerResultEnum.Defer => AttemptEndEnum.Defer,
            _ => throw new UnreachableException(),
        };
    }

    // The arguments of AttemptEnded for a claim whose outcome was written or refused by the fence, with the provider's
    // item: a retry and a give-up carry their reason, a retry and a defer the delay that the write counted, and a retry,
    // a give-up and a release the failure, if there was one; a refusal carries the failure alone. A completion and a
    // defer follow a result, so there is no failure with them.
    private static WorkAttemptEndedEventArgs Ended(AttemptWriteEnum write, WorkOutcome outcome, Exception? failure, bool written)
    {
        WorkItem item = outcome.Claim.Item;

        if (!written)
        {
            return new WorkAttemptEndedEventArgs(item, WorkAttemptOutcomeEnum.Refused, reason: null, failure, delay: null);
        }

        return write switch
        {
            AttemptWriteEnum.Complete => new WorkAttemptEndedEventArgs(item, WorkAttemptOutcomeEnum.Completed, null, null, null),
            AttemptWriteEnum.Retry => new WorkAttemptEndedEventArgs(item, WorkAttemptOutcomeEnum.Retried, outcome.Reason, failure, outcome.Delay),
            AttemptWriteEnum.GiveUp => new WorkAttemptEndedEventArgs(item, WorkAttemptOutcomeEnum.Dead, outcome.Reason, failure, null),
            AttemptWriteEnum.Release => new WorkAttemptEndedEventArgs(item, WorkAttemptOutcomeEnum.Released, null, failure, null),
            AttemptWriteEnum.Defer => new WorkAttemptEndedEventArgs(item, WorkAttemptOutcomeEnum.Deferred, null, null, outcome.Delay),
            _ => throw new UnreachableException(),
        };
    }

    // The reason of the give-up of a claim beyond the attempt limit, whose lease ended before without an outcome.
    private string BeyondLimitReason(WorkItem item)
    {
        return $"Attempt {item.Attempt} is beyond the attempt limit of {_worker.Queue.AttemptLimit}: "
            + "the lease of the attempt before it ended without an outcome.";
    }

    // The reason of a retry or a give-up: the handler's own, the text of the failure, or the sentence of a retry without
    // a reason; cut to what the store keeps.
    private static string ReasonOf(WorkHandlerResult? result, Exception? failure)
    {
        string reason = result?.Reason ?? failure?.ToString() ?? "The handler asked for a retry.";

        return WorkChecks.CutReason(reason);
    }
}
