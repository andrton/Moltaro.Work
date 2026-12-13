using System.Data;
using System.Data.Common;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// The enqueue in the caller's transaction (rule 1 of concept section 3): an item exists only if that transaction
// commits, as a second enqueue of the same key on a coalescing queue shows, and two transactions that enqueue one key
// at once leave one item (docs/storage.md, "Errors"); an enqueue that waits for another transaction ends cancelled when
// its token is cancelled (docs/storage.md, "Cancellation"); the key of a log or run item keeps a second item out while
// the first is active; only a transaction of the store's own database is taken, which every store checks from its
// contract on; and the wake after the commit sets the signal of each queue enqueued into (rule 2 and the remarks of
// WorkQueue).
public abstract class EnqueueConformance
{
    private readonly ConformanceDatabase _database;

    protected EnqueueConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    // A refusal by the call, before any task exists, so that the caller's transaction stays open for its other
    // enqueues and its commit.
    [Fact]
    public void An_enqueue_on_a_transaction_of_another_database_is_refused_by_the_call()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        var transaction = new FakeDbTransaction(new FakeDbConnection());

        Assert.Throws<ArgumentException>(
            "transaction",
            () => { _ = store.EnqueueAsync(transaction, queue, "invoice-7", null, null, null, cancellationToken); });
    }

    [Fact]
    public async Task After_a_rolled_back_enqueue_the_same_key_is_added_again()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, null, cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
        }

        WorkEnqueueResult again = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Added, again.Status);
    }

    [Fact]
    public async Task After_a_committed_enqueue_the_same_key_coalesces_into_its_item()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        WorkEnqueueResult first = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkEnqueueResult second = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Added, first.Status);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, second.Status);
        Assert.Equal(first.ItemId, second.ItemId);
    }

    // The second transaction began, and read, before the first commits, as a request that runs beside another does; its
    // enqueue may have to wait for the first transaction's row. A provider either refuses it with an error that it
    // documents for an enqueue at REPEATABLE READ, a conflict that a retry of the transaction may resolve and that
    // the driver marks transient, or lets it wait and coalesce into the first transaction's item.
    [Fact]
    public async Task Two_transactions_that_enqueue_one_key_at_once_leave_one_item()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        await using DbConnection firstConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbConnection secondConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction first = await firstConnection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using DbTransaction second = await secondConnection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await ReadSchemaVersionAsync(first, cancellationToken);
        await ReadSchemaVersionAsync(second, cancellationToken);

        WorkEnqueueResult added = await store.EnqueueAsync(first, queue, "invoice-7", null, null, null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, added.Status);
        Task<WorkEnqueueResult> waiting = store.EnqueueAsync(second, queue, "invoice-7", null, null, null, cancellationToken);
        await first.CommitAsync(cancellationToken);

        try
        {
            WorkEnqueueResult coalesced = await waiting;
            await second.CommitAsync(cancellationToken);

            Assert.Equal(WorkEnqueueStatusEnum.Coalesced, coalesced.Status);
            Assert.Equal(added.ItemId, coalesced.ItemId);
        }
        catch (DbException refused)
        {
            await second.RollbackAsync(cancellationToken);

            Assert.True(refused.IsTransient, $"The enqueue failed with an error that is not transient: {refused}");
        }

        // One item of the key, the first transaction's, into which a later enqueue coalesces.
        WorkEnqueueResult later = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, later.Status);
        Assert.Equal(added.ItemId, later.ItemId);
    }

    // Several transactions at once, each at the isolation its connection gives it, enqueue new keys and commit, as the
    // concurrent requests of an application do; the keys of the transactions sort among each other. Every item is then
    // waiting. On MySQL that isolation is REPEATABLE READ, at which InnoDB copies an explicit lock of a row that the
    // transaction inserted as a gap lock when a page of the key tables splits: an enqueue of a new key that updated a row
    // it inserted would have these transactions wait for each other and deadlock (1213).
    [Theory]
    [InlineData(4, 120)]
    [InlineData(20, 7500, Traits = ["Category", "Scale"])]
    public async Task Many_new_keys_that_concurrent_transactions_enqueue_at_the_default_isolation_all_commit(
        int transactions,
        int items)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        await Task.WhenAll(Enumerable.Range(0, transactions).Select(async transaction =>
        {
            await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
            await using DbTransaction enqueuing = await connection.BeginTransactionAsync(cancellationToken);

            for (int invoice = transaction; invoice < items; invoice += transactions)
            {
                WorkEnqueueResult enqueued = await store.EnqueueAsync(enqueuing, queue, $"invoice-{invoice}", null, null, null, cancellationToken);
                Assert.Equal(WorkEnqueueStatusEnum.Added, enqueued.Status);
            }

            await enqueuing.CommitAsync(cancellationToken);
        }));

        Assert.Equal(items, (await store.GetNextDueAsync(queue, cancellationToken)).Depth);
    }

    // The enqueue of a key that another transaction's uncommitted enqueue added waits for that transaction. Its token
    // is cancelled once it waits, and its task ends cancelled, whatever the driver reports of the command it cancelled:
    // that is the caller's cancellation, not a database error.
    [Fact]
    public async Task An_enqueue_that_waits_for_a_lock_ends_cancelled_when_its_token_is_cancelled()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        await using DbConnection firstConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbConnection secondConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction first = await firstConnection.BeginTransactionAsync(cancellationToken);
        await using DbTransaction second = await secondConnection.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(first, queue, "invoice-7", null, null, null, cancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task<WorkEnqueueResult> waiting = store.EnqueueAsync(second, queue, "invoice-7", null, null, null, cancellation.Token);
        await _database.WaitUntilBlockedAsync(firstConnection, cancellationToken);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(waiting.IsCanceled);
        await second.RollbackAsync(cancellationToken);
        await first.RollbackAsync(cancellationToken);
    }

    // Each queue has a member, as a worker of it joins its signal. The transaction enqueues twice into one queue
    // and once into the other: the wake sets each queue's key once, and the enqueues and the commit set nothing.
    [Fact]
    public async Task The_wake_after_the_commit_signals_the_member_of_each_queue_enqueued_into_once_per_queue()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue invoices = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue orders = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await using SignalHost signals = LoopbackSignalHost.Create();
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(_database.CreateStore(), signals);

        using ISignalSubscription invoiceMember = signals.Subscribe("moltaro.work." + invoices.Name, "moltaro.work");
        using ISignalSubscription orderMember = signals.Subscribe("moltaro.work." + orders.Name, "moltaro.work");
        Assert.Equal(SignalWaitResultEnum.Joined, await invoiceMember.WaitAsync(null, cancellationToken));
        Assert.Equal(SignalWaitResultEnum.Joined, await orderMember.WaitAsync(null, cancellationToken));
        Task<SignalWaitResultEnum> invoiceSignal = invoiceMember.WaitAsync(null, cancellationToken).AsTask();
        Task<SignalWaitResultEnum> orderSignal = orderMember.WaitAsync(null, cancellationToken).AsTask();

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            WorkTransaction work = client.Join(transaction);

            await work.EnqueueAsync(invoices, key: "invoice-7", cancellationToken: cancellationToken);
            await work.EnqueueAsync(invoices, key: "invoice-8", cancellationToken: cancellationToken);
            await work.EnqueueAsync(orders, key: "order-7", cancellationToken: cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            Assert.Equal(0, sets.Value);

            await work.WakeAsync(cancellationToken);
        }

        Assert.Equal(SignalWaitResultEnum.Signaled, await invoiceSignal);
        Assert.Equal(SignalWaitResultEnum.Signaled, await orderSignal);
        Assert.Equal(2, sets.Value);
    }

    [Theory]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task An_enqueue_of_a_log_or_run_key_that_an_active_item_has_reports_KeyActive_and_writes_nothing(
        WorkShapeEnum shape)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();

        WorkEnqueueResult first = await _database.EnqueueCommittedAsync(store, queue, "mail-7", null, cancellationToken);
        WorkEnqueueResult second = await _database.EnqueueCommittedAsync(store, queue, "mail-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Added, first.Status);
        Assert.Equal(WorkEnqueueStatusEnum.KeyActive, second.Status);
        Assert.Equal(first.ItemId, second.ItemId);

        // One item only, the first.
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(first.ItemId, claim.Item.Id);
    }

    // A read in the transaction, the same SQL in every provider, so that a transaction at REPEATABLE READ takes its
    // snapshot here.
    private static async Task ReadSchemaVersionAsync(DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using DbCommand read = transaction.Connection!.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT version FROM moltaro_work_schema";

        await read.ExecuteScalarAsync(cancellationToken);
    }
}
