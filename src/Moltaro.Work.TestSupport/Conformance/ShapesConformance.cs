using System.Data.Common;
using System.Globalization;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// The shapes with a payload (concept section 3, W2, PQ2, PQ4): a log or run item carries its payload to its handler; an
// enqueue without a key adds an item each time; a key keeps a second item out while the first is active, waiting for
// an enqueue of it that is not committed yet and keeping the active item locked until the caller's transaction ends, and
// is free again once the first finished or died; a log item is deleted after success and a run is kept finished with
// its history, which an application reads with its own SQL; and a requeue of a dead run never takes the key of an
// active item, also one enqueued at the same moment.
public abstract class ShapesConformance
{
    // How long a case waits for an event that a right store brings at once: an operation that must not wait for a lock
    // of another transaction, or one that must reach such a lock, fails the case instead of holding it.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private readonly ConformanceDatabase _database;

    protected ShapesConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    // An empty payload is an item without data, not one without a payload; text outside ASCII is stored as it is.
    [Theory]
    [InlineData("")]
    [InlineData("{\"order\":17,\"mail\":\"confirmation\"}")]
    [InlineData("{\"greeting\":\"Grüße \U0001F600\"}")]
    public async Task A_log_items_payload_reaches_its_handler(string payload)
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await EnqueueCommittedAsync(store, queue, key: null, payload, cancellationToken);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return Task.FromResult(WorkHandlerResult.Completed);
        });

        await using var worker = ConformanceWorker.Start(store, queue, handler);
        WorkItem handled = await started.Task.WaitAsync(cancellationToken);

        Assert.Equal(enqueued.ItemId, handled.Id);
        Assert.Equal(payload, handled.Payload);
        Assert.Null(handled.Key);
    }

    [Theory]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task Two_enqueues_without_a_key_are_two_items(WorkShapeEnum shape)
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();

        WorkEnqueueResult first = await EnqueueCommittedAsync(store, queue, key: null, "{}", cancellationToken);
        WorkEnqueueResult second = await EnqueueCommittedAsync(store, queue, key: null, "{}", cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Added, first.Status);
        Assert.Equal(WorkEnqueueStatusEnum.Added, second.Status);
        Assert.NotEqual(first.ItemId, second.ItemId);
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal([first.ItemId, second.ItemId], claims.Select(claim => claim.Item.Id).Order());
    }

    // The key is active while its item waits and while it is held; once the item completed, it is free.
    [Theory]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task Once_the_item_of_a_key_completed_the_key_adds_a_new_item(WorkShapeEnum shape)
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first = await EnqueueCommittedAsync(store, queue, "mail-7", "{}", cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        WorkEnqueueResult whileHeld = await EnqueueCommittedAsync(store, queue, "mail-7", "{}", cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.KeyActive, whileHeld.Status);
        Assert.Equal(first.ItemId, whileHeld.ItemId);

        Assert.True(await store.CompleteAsync(claim, cancellationToken));
        WorkEnqueueResult next = await EnqueueCommittedAsync(store, queue, "mail-7", "{}", cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Added, next.Status);
        Assert.NotEqual(first.ItemId, next.ItemId);
    }

    // The second transaction's enqueue waits for the first one's uncommitted item of the key, then finds it active.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_enqueue_of_a_key_that_an_uncommitted_enqueue_added_waits_for_it_and_adds_no_second_active_item(bool commit)
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first;
        Task<WorkEnqueueResult> second;

        await using DbConnection secondConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction secondTransaction = await secondConnection.BeginTransactionAsync(cancellationToken);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            first = await store.EnqueueAsync(transaction, queue, "mail-7", null, "{}", null, cancellationToken);
            Assert.Equal(WorkEnqueueStatusEnum.Added, first.Status);

            second = store.EnqueueAsync(secondTransaction, queue, "mail-7", null, "{}", null, cancellationToken);
            await WaitUntilBlockedAsync(connection, cancellationToken);
            Assert.False(second.IsCompleted);

            if (commit)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        WorkEnqueueResult result = await second;
        await secondTransaction.CommitAsync(cancellationToken);

        Assert.Equal(commit ? WorkEnqueueStatusEnum.KeyActive : WorkEnqueueStatusEnum.Added, result.Status);
        Assert.Equal(commit, result.ItemId == first.ItemId);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(result.ItemId, claim.Item.Id);
    }

    // The enqueue that found the key active keeps the active item's row locked, as a coalescing enqueue does, so the
    // holder's heartbeat skips it until the caller's transaction ends.
    [Fact]
    public async Task An_enqueue_that_finds_its_key_active_keeps_the_active_item_locked_until_its_transaction_ends()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        IWorkStore store = _database.CreateStore();
        await EnqueueCommittedAsync(store, queue, "import-7", "{}", cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        WorkHeartbeatResult heartbeat;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            WorkEnqueueResult active = await store.EnqueueAsync(transaction, queue, "import-7", null, "{}", null, cancellationToken);
            Assert.Equal(WorkEnqueueStatusEnum.KeyActive, active.Status);

            try
            {
                heartbeat = await store
                    .HeartbeatAsync([claim], ConformanceDatabase.Lease, cancellationToken)
                    .WaitAsync(Deadline, cancellationToken);
            }
            finally
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        Assert.Empty(heartbeat.Renewed);
        Assert.Empty(heartbeat.Refused);
        Assert.Same(claim, Assert.Single((await store.HeartbeatAsync([claim], ConformanceDatabase.Lease, cancellationToken)).Renewed));
    }

    // PQ2: a log item keeps no history.
    [Fact]
    public async Task A_log_item_is_deleted_after_success()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await EnqueueCommittedAsync(store, queue, key: null, "{}", cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.True(await store.CompleteAsync(claim, cancellationToken));

        Assert.Null(await ReadItemAsync(enqueued.ItemId, cancellationToken));
    }

    // PQ4: the run's row, as an application reads its history: finished, with both attempts, its times in order and the
    // reason of its failed attempt. The case moves the database's clock between the attempts, which moves every time of
    // the queue's rows alike.
    [Fact]
    public async Task A_run_is_kept_finished_with_its_attempts_its_times_and_its_last_reason()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult enqueued = await EnqueueCommittedAsync(store, queue, key: null, "{}", cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.RetryAsync(first, TimeSpan.FromSeconds(10), "The file was locked.", cancellationToken));
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        WorkClaim second = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.True(await store.CompleteAsync(second, cancellationToken));

        (int State, int Attempts, DateTime EnqueuedAt, DateTime? ClaimedAt, DateTime? FinishedAt, string? Reason)? row =
            await ReadItemAsync(enqueued.ItemId, cancellationToken);
        Assert.NotNull(row);
        Assert.Equal(3, row.Value.State);
        Assert.Equal(2, row.Value.Attempts);
        Assert.InRange(row.Value.ClaimedAt!.Value, row.Value.EnqueuedAt, row.Value.FinishedAt!.Value);
        Assert.Equal("The file was locked.", row.Value.Reason);

        // A finished run is never claimed again.
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    [Theory]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task A_dead_log_or_run_item_gives_up_its_key(WorkShapeEnum shape)
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "import-7", cancellationToken);

        WorkEnqueueResult next = await EnqueueCommittedAsync(store, queue, "import-7", "{}", cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Added, next.Status);
        Assert.NotEqual(dead.ItemId, next.ItemId);
    }

    // W8: the dead run stays dead while another run of its key is active, and is requeued once that run finished.
    [Fact]
    public async Task A_requeue_of_a_dead_run_reports_KeyActive_while_an_active_item_has_its_key()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "import-7", cancellationToken);
        WorkEnqueueResult active = await EnqueueCommittedAsync(store, queue, "import-7", "{}", cancellationToken);

        Assert.Equal(WorkRequeueStatusEnum.KeyActive, await store.RequeueAsync(queue, dead.ItemId, cancellationToken));

        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(active.ItemId, claim.Item.Id);
        Assert.True(await store.CompleteAsync(claim, cancellationToken));
        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, dead.ItemId, cancellationToken));
    }

    // W8: the enqueue of the key, in a transaction still open, has added an active run. The requeue waits for that
    // transaction and reports KeyActive once it committed, never the database's unique violation; once it rolled back,
    // the key is free and the dead run is requeued.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_requeue_of_a_dead_run_while_an_uncommitted_enqueue_adds_its_key_waits_and_reports_KeyActive_only_if_it_committed(bool commit)
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await EnqueueDeadAsync(store, queue, "import-7", cancellationToken);
        Task<WorkRequeueStatusEnum> requeue;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            WorkEnqueueResult added = await store.EnqueueAsync(transaction, queue, "import-7", null, "{}", null, cancellationToken);
            Assert.Equal(WorkEnqueueStatusEnum.Added, added.Status);

            requeue = store.RequeueAsync(queue, dead.ItemId, cancellationToken);
            await WaitUntilBlockedAsync(connection, cancellationToken);
            Assert.False(requeue.IsCompleted);

            if (commit)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        Assert.Equal(commit ? WorkRequeueStatusEnum.KeyActive : WorkRequeueStatusEnum.Requeued, await requeue);

        // One active run of the key: the enqueued one, or the requeued one as its first attempt.
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(!commit, claim.Item.Id == dead.ItemId);
        Assert.Equal(1, claim.Item.Attempt);
    }

    // An item of the key, claimed and given up: it is dead.
    private async Task<WorkEnqueueResult> EnqueueDeadAsync(
        IWorkStore store,
        WorkQueue queue,
        string key,
        CancellationToken cancellationToken)
    {
        WorkEnqueueResult enqueued = await EnqueueCommittedAsync(store, queue, key, "{}", cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.GiveUpAsync(claim, "The file is gone.", cancellationToken));

        return enqueued;
    }

    // Enqueues a log or run item in a transaction of its own and commits it.
    private async Task<WorkEnqueueResult> EnqueueCommittedAsync(
        IWorkStore store,
        WorkQueue queue,
        string? key,
        string payload,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        WorkEnqueueResult result = await store.EnqueueAsync(transaction, queue, key, null, payload, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return result;
    }

    // The row of an item, as an application reads the history of its runs with its own SQL (PQ4), the same SQL in every
    // provider; null once the item is deleted.
    private async Task<(int State, int Attempts, DateTime EnqueuedAt, DateTime? ClaimedAt, DateTime? FinishedAt, string? Reason)?> ReadItemAsync(
        long itemId,
        CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT state, attempts, enqueued_at, claimed_at, finished_at, reason FROM moltaro_work_item WHERE id = @id";
        DbParameter id = read.CreateParameter();
        id.ParameterName = "@id";
        id.Value = itemId;
        read.Parameters.Add(id);

        await using DbDataReader reader = await read.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (
            Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
            Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
            reader.GetDateTime(2),
            reader.IsDBNull(3) ? null : reader.GetDateTime(3),
            reader.IsDBNull(4) ? null : reader.GetDateTime(4),
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    // Waits until a session waits for a lock of blocker's transaction, at most Deadline.
    private async Task WaitUntilBlockedAsync(DbConnection blocker, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);

        await _database.WaitUntilBlockedAsync(blocker, deadline.Token);
    }
}
