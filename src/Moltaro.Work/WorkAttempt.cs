using System.Data.Common;
using System.Diagnostics;
using Moltaro.Work.Policy;

namespace Moltaro.Work;

// One claim on a lane: the handler with a token of its own, which the stop, the attempt's timeout and the end of the
// lease cancel, then the outcome written with the claim's fence, as AttemptPolicy decides it; in a queue whose
// HandleInTransaction is on, the handler in a transaction of the attempt, in which the outcome of its result is written
// and committed.
//
// Its members but RunAsync run on the worker's loop; RunAsync runs on the thread pool. The timeout and the lease are
// token sources on the client's clock, so that neither waits for the loop: the handler's token is cancelled at the
// lease's end, whatever the loop is doing. The loop owns the sources: WorkLanes disposes the attempt when it takes it
// out, so that no renewal meets a disposed source, and RunAsync disposes none of them.
internal sealed class WorkAttempt : IDisposable
{
    private readonly WorkWorker _worker;

    private readonly CancellationToken _stoppingToken;

    // Cancelled at the attempt's timeout, which counts from the start of the attempt on its lane, where its handler
    // starts at once.
    private readonly CancellationTokenSource _timeout;

    // Cancelled at the end of the lease, as LeasePolicy gives it, which a renewal moves, or at once when the lease is
    // lost.
    private readonly CancellationTokenSource _lease;

    // The token of the handler, which links the stop, the timeout and the lease.
    private readonly CancellationTokenSource _handlerToken;

    public WorkAttempt(WorkWorker worker, WorkClaim claim, DateTimeOffset claimSentAt, CancellationToken stoppingToken)
    {
        TimeProvider clock = worker.Client.TimeProvider;

        _worker = worker;
        _stoppingToken = stoppingToken;
        _timeout = new CancellationTokenSource(worker.AttemptTimeout, clock);
        _lease = new CancellationTokenSource(LeaseDelay(claimSentAt), clock);
        _handlerToken = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _timeout.Token, _lease.Token);
        RenewalSentAt = claimSentAt;
        Claim = claim;
    }

    // The claim of the attempt.
    public WorkClaim Claim { get; }

    // When the last renewal of the lease was sent, by the client's clock.
    public DateTimeOffset RenewalSentAt { get; private set; }

    // Until the timeout came or the lease ended or was lost.
    public bool Renewing => !_timeout.IsCancellationRequested && !_lease.IsCancellationRequested;

    // A heartbeat sent at sentAt renewed the lease, whose end moves with it. A lease that has ended stays ended.
    public void Renewed(DateTimeOffset sentAt)
    {
        RenewalSentAt = sentAt;
        _lease.CancelAfter(LeaseDelay(sentAt));
    }

    // Ends the lease at once: the handler's token is cancelled, and the lease is renewed no more. The handler's
    // callbacks run on the thread pool, not on the loop.
    public void LoseLease()
    {
        _ = _lease.CancelAsync();
    }

    // The arguments of AttemptEnded once the write was done or refused, and its transaction committed or rolled back,
    // faulted with the store's exception when a write in a transaction of the store's own or the commit of the
    // attempt's transaction failed; every attempt writes once in a transaction of the store's own, unless the outcome of
    // its result was written in its transaction. A write does not take the stop's token, nor does a commit: after the
    // stop each outcome is written once.
    public async Task<WorkAttemptEndedEventArgs> RunAsync()
    {
        WorkItem item = Claim.Item;
        WorkQueue queue = _worker.Queue;

        if (AttemptPolicy.IsBeyondLimit(item.Attempt, queue.AttemptLimit))
        {
            string beyond = $"Attempt {item.Attempt} is beyond the attempt limit of {queue.AttemptLimit}: "
                + "the lease of the attempt before it ended without an outcome.";

            return await GiveUpAsync(transaction: null, beyond, failure: null).ConfigureAwait(false);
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

    // Its token sources, and with them the timers of the timeout and the lease.
    public void Dispose()
    {
        _handlerToken.Dispose();
        _lease.Dispose();
        _timeout.Dispose();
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

    // The write of the handler's result or failure, as AttemptPolicy.GetWrite decides it, in transaction, or in one of
    // the store's own where it is null.
    private async Task<WorkAttemptEndedEventArgs> WriteAsync(DbTransaction? transaction, WorkHandlerResult? result, Exception? failure)
    {
        WorkQueue queue = _worker.Queue;

        AttemptEndEnum end = result?.Kind switch
        {
            WorkHandlerResultEnum.Completed => AttemptEndEnum.Completed,
            WorkHandlerResultEnum.GiveUp => AttemptEndEnum.GiveUp,
            WorkHandlerResultEnum.Retry or null => AttemptEndEnum.Retry,
            WorkHandlerResultEnum.Defer => AttemptEndEnum.Defer,
            _ => throw new UnreachableException(),
        };

        AttemptWriteEnum write = AttemptPolicy.GetWrite(end, Claim.Item.Attempt, queue.AttemptLimit, releasing: _stoppingToken.IsCancellationRequested);

        return write switch
        {
            AttemptWriteEnum.Complete => await CompleteAsync(transaction).ConfigureAwait(false),
            AttemptWriteEnum.Retry => await RetryAsync(transaction, ReasonOf(result, failure), failure).ConfigureAwait(false),
            AttemptWriteEnum.GiveUp => await GiveUpAsync(transaction, ReasonOf(result, failure), failure).ConfigureAwait(false),
            AttemptWriteEnum.Release => await ReleaseAsync(transaction, failure).ConfigureAwait(false),
            AttemptWriteEnum.Defer => await DeferAsync(transaction, result!.Delay!.Value).ConfigureAwait(false),
            _ => throw new UnreachableException(),
        };
    }

    private async Task<WorkAttemptEndedEventArgs> CompleteAsync(DbTransaction? transaction)
    {
        bool completed = await _worker.Client.Store.CompleteAsync(transaction, Claim, CancellationToken.None).ConfigureAwait(false);

        return Ended(completed ? WorkAttemptOutcomeEnum.Completed : WorkAttemptOutcomeEnum.Refused, reason: null, exception: null);
    }

    // The retry's delay is the backoff of its attempt, counted from the database's now.
    private async Task<WorkAttemptEndedEventArgs> RetryAsync(DbTransaction? transaction, string reason, Exception? failure)
    {
        WorkQueue queue = _worker.Queue;
        TimeSpan delay = AttemptPolicy.GetRetryDelay(Claim.Item.Attempt, queue.RetryDelay, queue.MaxRetryDelay);
        bool retried = await _worker.Client.Store
            .RetryAsync(transaction, Claim, delay, reason, CancellationToken.None)
            .ConfigureAwait(false);

        return retried
            ? Ended(WorkAttemptOutcomeEnum.Retried, reason, failure, delay)
            : Ended(WorkAttemptOutcomeEnum.Refused, reason: null, failure);
    }

    private async Task<WorkAttemptEndedEventArgs> GiveUpAsync(DbTransaction? transaction, string reason, Exception? failure)
    {
        bool givenUp = await _worker.Client.Store.GiveUpAsync(transaction, Claim, reason, CancellationToken.None).ConfigureAwait(false);

        return givenUp
            ? Ended(WorkAttemptOutcomeEnum.Dead, reason, failure)
            : Ended(WorkAttemptOutcomeEnum.Refused, reason: null, failure);
    }

    private async Task<WorkAttemptEndedEventArgs> ReleaseAsync(DbTransaction? transaction, Exception? failure)
    {
        bool released = await _worker.Client.Store
            .ReleaseAsync(transaction, Claim, TimeSpan.Zero, CancellationToken.None)
            .ConfigureAwait(false);

        return Ended(released ? WorkAttemptOutcomeEnum.Released : WorkAttemptOutcomeEnum.Refused, reason: null, failure);
    }

    // A defer is a release with the handler's delay, counted from the database's now; it writes no reason.
    private async Task<WorkAttemptEndedEventArgs> DeferAsync(DbTransaction? transaction, TimeSpan delay)
    {
        bool deferred = await _worker.Client.Store.ReleaseAsync(transaction, Claim, delay, CancellationToken.None).ConfigureAwait(false);

        return deferred
            ? Ended(WorkAttemptOutcomeEnum.Deferred, reason: null, exception: null, delay)
            : Ended(WorkAttemptOutcomeEnum.Refused, reason: null, exception: null);
    }

    // The arguments of AttemptEnded, with the provider's item and the delay that the write of the outcome counted, if
    // any.
    private WorkAttemptEndedEventArgs Ended(
        WorkAttemptOutcomeEnum outcome,
        string? reason,
        Exception? exception,
        TimeSpan? delay = null)
    {
        return new WorkAttemptEndedEventArgs(Claim.Item, outcome, reason, exception, delay);
    }

    // The reason of a retry or a give-up: the handler's own, the text of the failure, or the sentence of a retry without
    // a reason; cut to what the store keeps.
    private static string ReasonOf(WorkHandlerResult? result, Exception? failure)
    {
        string reason = result?.Reason ?? failure?.ToString() ?? "The handler asked for a retry.";

        return WorkChecks.CutReason(reason);
    }

    // The delay of the lease's token source, from now to the end of a lease renewed at renewalSentAt. A lease is at most
    // the longest timer of TimeProvider, so the source never fires early.
    private TimeSpan LeaseDelay(DateTimeOffset renewalSentAt)
    {
        DateTimeOffset leaseEnd = LeasePolicy.GetLeaseEnd(renewalSentAt, _worker.LeaseDuration);

        return TimerDelay.Until(leaseEnd, _worker.Client.TimeProvider.GetUtcNow());
    }
}
