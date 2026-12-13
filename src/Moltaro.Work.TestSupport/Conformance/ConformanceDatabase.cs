using System.Data;
using System.Data.Common;

namespace Moltaro.Work.TestSupport.Conformance;

// The real database of a provider's conformance suite, derived once by each provider's test project: the suite of
// PostgreSQL and of SQL Server has one database per run, which every test shares, and MySQL's one database per test
// class, whose cases run one after another. The database is created, given the provider's schema scripts and dropped
// at the end. Its tests share it, each with queues of its own name, so that no test sees the items of another. It also
// holds the steps that the cases of several areas share.
public abstract class ConformanceDatabase : IAsyncDisposable
{
    // The lease of every claim of the suite, long enough that no lease ends while a test runs unless the test moves the
    // database's clock.
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    // The longest a case waits for what a right store or worker does at once, so that a wrong one fails the case instead
    // of holding the run: an operation that must not wait for a lock of another transaction, or one that must reach such
    // a lock.
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    // The delay of a retry and of a defer of WriteAsync: far longer than any case runs, so that a case that compares the
    // due time of such a write with one written later tells a dropped or wrong delay from a slow run.
    public static readonly TimeSpan WriteDelay = TimeSpan.FromHours(1);

    // How far before the end of a long duration the database's clock is moved first, where the duration has not ended.
    public static readonly TimeSpan BeforeTheEnd = TimeSpan.FromMinutes(1);

    // SqlClient and MySqlConnector send BEGIN and COMMIT separately. Npgsql sends BEGIN with the next command.
    public virtual int TransactionRequests => 2;

    // A new store of the provider over the database, as another process would create it.
    public abstract IWorkStore CreateStore();

    // A new store as CreateStore makes one, over a data source of its own whose commands, and no other store's, add to
    // statements. The data source is disposed with the database.
    public abstract IWorkStore CreateStore(StatementCount statements);

    // A new store of the provider over a data source of a server that cannot be reached: every operation fails with the
    // driver's DbException, as when the database is down. The data source is disposed with the database.
    public abstract IWorkStore CreateUnreachableStore();

    // A database of its own on the same server, created empty, without the schema, for a case of the area Schema or one
    // whose many items would burden the database. The case disposes it, which drops it.
    public abstract Task<ConformanceDatabase> CreateEmptyDatabaseAsync(CancellationToken cancellationToken);

    // Drops the database.
    public abstract ValueTask DisposeAsync();

    // The provider's schema script of one version, as GetSchemaScript of its store returns it.
    public abstract string GetSchemaScript(int version);

    // Applies the provider's schema script of one version to the database, as a migration tool does: in one
    // transaction where the database's DDL is transactional.
    public abstract Task ApplySchemaScriptAsync(int version, CancellationToken cancellationToken);

    // An open connection to the database, for a transaction of the caller. The caller disposes it.
    public abstract Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken);

    // As above, over a data source of its own whose commands, and no other's, add to statements, as CreateStore of a
    // StatementCount counts them: for a transaction of the caller in which a store's command is counted. The data source
    // is disposed with the database.
    public abstract Task<DbConnection> OpenConnectionAsync(StatementCount statements, CancellationToken cancellationToken);

    // Every row of the schema's version table, in order: one row, the schema's version, once a call or a script
    // completed.
    public async Task<List<int>> ReadSchemaVersionsAsync(CancellationToken cancellationToken)
    {
        await using DbConnection connection = await OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT version FROM moltaro_work_schema ORDER BY version";

        var versions = new List<int>();

        await using (DbDataReader reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                versions.Add(reader.GetInt32(0));
            }
        }

        return versions;
    }

    // Completes once a session waits for a lock that the transaction of blocker holds, as the overload below.
    public Task WaitUntilBlockedAsync(DbConnection blocker, CancellationToken cancellationToken)
    {
        return WaitUntilBlockedAsync(1, blocker, cancellationToken);
    }

    // Completes once count sessions wait for a lock that the transaction of blocker holds, also one queued behind another
    // session that waits for it, so that a case knows that the operations it started have reached that lock before the
    // case goes on, at most Deadline after its call.
    public async Task WaitUntilBlockedAsync(int count, DbConnection blocker, CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = StartDeadline(cancellationToken);

        await WaitUntilBlockedCoreAsync(count, blocker, deadline.Token);
    }

    // Ends the session of connection from another session, as an administrator or a failover would, and completes once
    // the server has ended it: the server rolls its open transaction back, and the connection's next command fails.
    public abstract Task EndSessionAsync(DbConnection connection, CancellationToken cancellationToken);

    // The isolation of transaction as its session reports it, read in the transaction.
    public abstract Task<IsolationLevel> ReadIsolationAsync(DbTransaction transaction, CancellationToken cancellationToken);

    // Moves the database's clock forward for one queue, so that a test never waits for a due time, a lease end or a
    // retention: every time of the queue's items, and the due time of each of its pending reports, is shifted back by
    // "by".
    public abstract Task MoveClockAsync(WorkQueue queue, TimeSpan by, CancellationToken cancellationToken);

    // Writes count dead runs of the queue, without a key, ended in the last count milliseconds, with one command of the
    // provider's SQL: much faster than as many give-ups, and the rows they leave, but without their reports. The command
    // may take five minutes, because a million rows take longer than a driver's default of 30 seconds.
    public abstract Task InsertDeadAsync(WorkQueue queue, int count, CancellationToken cancellationToken);

    // The database's clock now, as the provider's SQL reads it, so that a case bounds a time that a write counted from
    // the database's now by the database's times before and after the write, never by a span of real time.
    public abstract Task<DateTime> ReadNowAsync(CancellationToken cancellationToken);

    // The ids of the queue's items that hold their key, as the provider's schema records it: the column active_key on
    // PostgreSQL and SQL Server, the tables of the active keys on MySQL, which has no such column.
    public abstract Task<HashSet<long>> ReadKeyHoldersAsync(WorkQueue queue, CancellationToken cancellationToken);

    // Moves the database's clock of the queue to a minute before the end of duration, where ended is false, and then to
    // the end, where it is true.
    public async Task AssertEndsAtItsWholeDurationAsync(
        WorkQueue queue,
        TimeSpan duration,
        Func<Task<bool>> ended,
        CancellationToken cancellationToken)
    {
        await MoveClockAsync(queue, duration - BeforeTheEnd, cancellationToken);
        Assert.False(await ended());

        await MoveClockAsync(queue, BeforeTheEnd, cancellationToken);
        Assert.True(await ended());
    }

    // A queue of a name of its own, so that a test sees only its own items.
    public static WorkQueue CreateQueue(WorkShapeEnum shape, WorkQueueOptions? options = null)
    {
        return new WorkQueue("conformance-" + Guid.NewGuid().ToString("N"), shape, options);
    }

    // A source of the token of a wait of the case: the case's token cancels it, and so does Deadline after its start.
    // The case disposes it.
    public static CancellationTokenSource StartDeadline()
    {
        return StartDeadline(TestContext.Current.CancellationToken);
    }

    // As above, cancelled by cancellationToken instead of the case's token: the one place that makes a token source of
    // Deadline.
    public static CancellationTokenSource StartDeadline(CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);

        return deadline;
    }

    // Enqueues an item in a transaction of its own and commits it, so that the item is waiting once this returns. A log
    // or run item carries the payload "{}", as every one carries a payload.
    public Task<WorkEnqueueResult> EnqueueCommittedAsync(
        IWorkStore store,
        WorkQueue queue,
        string key,
        string? scope,
        CancellationToken cancellationToken)
    {
        return EnqueueCommittedAsync(store, queue, key, scope, delay: null, cancellationToken);
    }

    // As above, due after delay, without a wake.
    public async Task<WorkEnqueueResult> EnqueueCommittedAsync(
        IWorkStore store,
        WorkQueue queue,
        string key,
        string? scope,
        TimeSpan? delay,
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
            delay,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return result;
    }

    // An item of the key, claimed and given up: it is dead. The queue has no other claimable item, so the claim takes it.
    public async Task<WorkEnqueueResult> EnqueueDeadAsync(
        IWorkStore store,
        WorkQueue queue,
        string key,
        CancellationToken cancellationToken)
    {
        WorkEnqueueResult enqueued = await EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(null, claim, "The item is gone.", cancellationToken));

        return enqueued;
    }

    // Takes and completes every pending report of the queue, through a store of its own whose statements count nowhere,
    // as a worker that reported its dead items before the case started: a worker of the case then takes no report, so
    // that a case of another area counts only its own statements.
    public async Task CompleteReportsAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        IWorkStore store = CreateStore();

        while (true)
        {
            IReadOnlyList<WorkDeadReport> reports = await store.TakeReportsAsync(queue, 10, Lease, cancellationToken);

            if (reports.Count == 0)
            {
                return;
            }

            foreach (WorkDeadReport report in reports)
            {
                Assert.True(await store.CompleteReportAsync(report, cancellationToken));
            }
        }
    }

    // Enqueues an item through the client in a transaction of its own, commits it and wakes the workers, as an
    // application does.
    public async Task<WorkEnqueueResult> CommitAndWakeAsync(
        WorkClient client,
        WorkQueue queue,
        string key,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = client.Join(transaction);

        WorkEnqueueResult enqueued = await work.EnqueueAsync(queue, key: key, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await work.WakeAsync(cancellationToken);

        return enqueued;
    }

    // Whether a claim of one item takes one.
    public static async Task<bool> ClaimsAnyAsync(IWorkStore store, WorkQueue queue, CancellationToken cancellationToken)
    {
        return (await store.ClaimAsync(queue, 1, Lease, cancellationToken)).Claims.Count > 0;
    }

    // Claims a batch, which takes the count it asks for.
    public static async Task<IReadOnlyList<WorkClaim>> ClaimBatchAsync(
        IWorkStore store,
        WorkQueue queue,
        int batch,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, batch, Lease, cancellationToken)).Claims;
        Assert.Equal(batch, claims.Count);

        return claims;
    }

    // The statements that write sent per claim, each write accepted.
    public static async Task<double> CountPerItemAsync(
        StatementCount statements,
        IReadOnlyList<WorkClaim> claims,
        Func<WorkClaim, Task<bool>> write)
    {
        int before = statements.Value;

        foreach (WorkClaim claim in claims)
        {
            Assert.True(await write(claim));
        }

        return (double)(statements.Value - before) / claims.Count;
    }

    // One of the writes that end a hold, by its name: "complete", "retry", "give-up", "release" or "defer", a release
    // with a delay, as the worker writes a handler's defer. A retry and a defer are due after WriteDelay.
    public static Task<bool> WriteAsync(IWorkStore store, WorkClaim claim, string write, CancellationToken cancellationToken)
    {
        return write switch
        {
            "complete" => store.CompleteAsync(null, claim, cancellationToken),
            "retry" => store.RetryAsync(null, claim, WriteDelay, "The invoice was locked.", cancellationToken),
            "give-up" => store.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken),
            "defer" => store.ReleaseAsync(null, claim, WriteDelay, cancellationToken),
            _ => store.ReleaseAsync(null, claim, TimeSpan.Zero, cancellationToken),
        };
    }

    // The provider's part of WaitUntilBlockedAsync: it observes the waits and never sleeps, and the token bounds it.
    protected abstract Task WaitUntilBlockedCoreAsync(int count, DbConnection blocker, CancellationToken cancellationToken);
}
