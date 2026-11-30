using System.Data.Common;

namespace Moltaro.Work.TestSupport.Conformance;

// The real database of one run of a provider's conformance suite, derived once by each provider's test project. The run
// creates the database, applies the provider's schema script and drops the database at the end. The tests share it,
// each with queues of its own name, so that no test sees the items of another.
public abstract class ConformanceDatabase : IAsyncDisposable
{
    // The lease of every claim of the suite, long enough that no lease ends while a test runs unless the test moves the
    // database's clock.
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    // Whether the provider's store is implemented beyond its checks. A shared case of the sprints that implement the
    // store on PostgreSQL first begins with Assert.SkipUnless(StoreImplemented, SkipReason.NotImplemented), so that it
    // runs where the store is implemented and is skipped elsewhere (exception X3 of docs/work/exceptions.md).
    public abstract bool StoreImplemented { get; }

    // A new store of the provider over the run's database, as another process would create it.
    public abstract IWorkStore CreateStore();

    // A new store as CreateStore makes one, over a data source of its own whose commands, and no other store's, add to
    // statements. The run disposes the data source.
    public abstract IWorkStore CreateStore(StatementCount statements);

    // A new store of the provider over a data source of a server that cannot be reached: every operation fails with the
    // driver's DbException, as when the database is down. The run disposes the data source.
    public abstract IWorkStore CreateUnreachableStore();

    // A database of its own on the run's server, created empty, without the schema, for a case of the area Schema or one
    // whose many items would burden the run's database. The case disposes it, which drops it.
    public abstract Task<ConformanceDatabase> CreateEmptyDatabaseAsync(CancellationToken cancellationToken);

    // Drops the database.
    public abstract ValueTask DisposeAsync();

    // An open connection to the run's database, for a transaction of the caller. The caller disposes it.
    public abstract Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken);

    // Completes once a session waits for a lock that the transaction of blocker holds, so that a case knows that an
    // operation it started has reached that lock before the case goes on. It observes the wait and never sleeps; the
    // case's token bounds it.
    public abstract Task WaitUntilBlockedAsync(DbConnection blocker, CancellationToken cancellationToken);

    // Moves the database's clock forward for one queue, so that a test never waits for a due time, a lease end or a
    // retention: one statement shifts every time of the queue's items back by "by".
    public abstract Task MoveClockAsync(WorkQueue queue, TimeSpan by, CancellationToken cancellationToken);

    // A queue of a name of its own, so that a test sees only its own items.
    public static WorkQueue CreateQueue(WorkShapeEnum shape, WorkQueueOptions? options = null)
    {
        return new WorkQueue("conformance-" + Guid.NewGuid().ToString("N"), shape, options);
    }

    // Enqueues an item in a transaction of its own and commits it, so that the item is waiting once this returns. A log
    // or run item carries the payload "{}", as every one carries a payload.
    public async Task<WorkEnqueueResult> EnqueueCommittedAsync(
        IWorkStore store,
        WorkQueue queue,
        string key,
        string? scope,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        WorkEnqueueResult result = await store.EnqueueAsync(
            transaction,
            queue,
            key,
            scope,
            payload: queue.Shape == WorkShapeEnum.Coalescing ? null : "{}",
            delay: null,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return result;
    }
}
