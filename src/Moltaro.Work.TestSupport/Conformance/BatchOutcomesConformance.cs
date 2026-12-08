using System.Data.Common;
using System.Globalization;

namespace Moltaro.Work.TestSupport.Conformance;

// The outcomes of a batch (R6 of Epic 4 and the remarks of IWorkStore.WriteOutcomesAsync): one command writes the
// outcomes of a batch of any size and any mix of kinds; each outcome leaves the rows that its single write leaves, the
// item's, its report's and its scope's, also for a coalescing item marked to run again; each is fenced on its own, so
// that a claim whose fence no longer holds is refused while the others are written, and an old holder's batch after a
// takeover changes nothing; and the command locks in key order, never in its input's, so that it and a caller's
// transaction that enqueues its keys in key order both commit, and so do two batches over the same items in opposite
// orders, with a key or without.
//
// A case writes twins: two items of one shape, claimed together, one written by its single write and the other by
// the batch, each named by its key. The rows are read with the same SQL in every provider, as an application reads the
// tables.
public abstract class BatchOutcomesConformance
{
    // The writes of ConformanceDatabase.WriteAsync, each of which an outcome of the batch matches with the same values.
    private static readonly string[] Writes = ["complete", "retry", "give-up", "release", "defer"];

    // The most that the due times of two twins may differ: their writes are a moment apart, and a wrong delay of a retry
    // or a defer is 10 seconds off.
    private static readonly TimeSpan DueTolerance = TimeSpan.FromSeconds(5);

    private readonly ConformanceDatabase _database;

    protected BatchOutcomesConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    public static TheoryData<WorkShapeEnum, string> ShapesAndWrites { get; } = CreateShapesAndWrites();

    [Theory]
    [MemberData(nameof(ShapesAndWrites))]
    public async Task Each_outcome_alone_leaves_the_rows_of_its_single_write(WorkShapeEnum shape, string write)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        await AssertSameRowsAsync(shape, [write], marked: false, cancellationToken);
    }

    [Theory]
    [InlineData(WorkShapeEnum.Coalescing)]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task Every_outcome_mixed_in_one_batch_leaves_the_rows_of_its_single_write(WorkShapeEnum shape)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        await AssertSameRowsAsync(shape, Writes, marked: false, cancellationToken);
    }

    // A coalescing item enqueued again while held is marked to run again: a completion makes it waiting at the mark's
    // due time, and a give-up revives it, as their single writes do.
    [Fact]
    public async Task Every_outcome_of_coalescing_items_marked_to_run_again_leaves_the_rows_of_its_single_write()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        await AssertSameRowsAsync(WorkShapeEnum.Coalescing, Writes, marked: true, cancellationToken);
    }

    // The kinds of the outcomes take turns, so that a batch of 10 or 50 holds every kind.
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(50)]
    public async Task The_outcomes_of_a_batch_of_any_size_are_written_in_one_command(int count)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int line = 1; line <= count; line++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"line-{line}", null, cancellationToken);
        }

        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, count, cancellationToken);
        WorkOutcome[] outcomes = [.. claims.Select((claim, index) => OutcomeOf(claim, Writes[index % Writes.Length]))];
        var statements = new StatementCount();

        IReadOnlyList<bool> written = await _database.CreateStore(statements).WriteOutcomesAsync(outcomes, cancellationToken);

        Assert.Equal(Enumerable.Repeat(true, count), written);
        Assert.Equal(1, statements.Value);
    }

    // The second claim's item is released by its single write and claimed again by another store, a takeover with a new
    // fence; the batch's outcome of it is refused and changes nothing of the new holder's claim.
    [Fact]
    public async Task A_claim_whose_fence_no_longer_holds_is_refused_and_the_other_outcomes_of_its_batch_are_written()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        IWorkStore other = _database.CreateStore();

        foreach (string key in new[] { "line-1", "line-2", "line-3" })
        {
            await _database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        }

        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, 3, cancellationToken);
        WorkClaim reclaimed = claims.Single(claim => claim.Item.Key == "line-2");
        Assert.True(await store.ReleaseAsync(null, reclaimed, TimeSpan.Zero, cancellationToken));
        WorkClaim taken = Assert.Single((await other.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(reclaimed.Item.Id, taken.Item.Id);

        IReadOnlyList<bool> written = await store.WriteOutcomesAsync(
            [.. claims.Select(claim => OutcomeOf(claim, "complete"))],
            cancellationToken);

        Assert.Equal(claims.Select(claim => claim != reclaimed), written);

        // The completed coalescing items are deleted, and the new holder still holds its item.
        foreach (WorkClaim claim in claims.Where(claim => claim != reclaimed))
        {
            Assert.Null(await ReadRowsAsync(queue, claim.Item.Id, cancellationToken));
        }

        Assert.Same(taken, Assert.Single((await other.HeartbeatAsync([taken], ConformanceDatabase.Lease, cancellationToken)).Renewed));
        Assert.True(await other.CompleteAsync(null, taken, cancellationToken));
    }

    // The leases ended by the database's clock, and another store claimed both items again: the first holder's batch,
    // a completion and a give-up, is refused whole and writes no report.
    [Fact]
    public async Task The_batch_of_an_old_holder_after_a_takeover_is_refused_and_changes_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        IWorkStore other = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "line-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "line-2", null, cancellationToken);
        IReadOnlyList<WorkClaim> old = await ConformanceDatabase.ClaimBatchAsync(store, queue, 2, cancellationToken);

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        IReadOnlyList<WorkClaim> current = await ConformanceDatabase.ClaimBatchAsync(other, queue, 2, cancellationToken);

        IReadOnlyList<bool> written = await store.WriteOutcomesAsync(
            [OutcomeOf(old[0], "complete"), OutcomeOf(old[1], "give-up")],
            cancellationToken);

        Assert.Equal([false, false], written);

        foreach (WorkClaim claim in current)
        {
            ItemRows rows = (await ReadRowsAsync(queue, claim.Item.Id, cancellationToken))!;
            Assert.Equal(2, rows.State);
            Assert.Equal(2, rows.Attempts);
            Assert.Equal(claim.Fence, rows.Fence);
            Assert.Null(rows.ReportFence);
        }

        Assert.Equal(2, (await other.HeartbeatAsync(current, ConformanceDatabase.Lease, cancellationToken)).Renewed.Count);
    }

    // The keys are enqueued in reverse key order, so that the claim, in the order of due time and id, holds them in
    // reverse key order too, the order in which the batch is passed. The caller's enqueue of the first key marks its held
    // item and locks it, and the outcome waits for it; the caller then enqueues the other keys, which an outcome that
    // locked them in its input's order would hold: the two would deadlock. Locked in key order, the outcome holds no row
    // while it waits, and both commit, the outcome applying the caller's marks.
    [Fact]
    public async Task A_batch_claimed_out_of_key_order_and_a_caller_that_enqueues_its_keys_in_key_order_both_commit()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        foreach (string key in new[] { "line-3", "line-2", "line-1" })
        {
            await _database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        }

        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, 3, cancellationToken);
        Assert.Equal(["line-3", "line-2", "line-1"], claims.Select(claim => claim.Item.Key));
        Task<IReadOnlyList<bool>> outcome;
        var enqueued = new List<WorkEnqueueResult>();

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            enqueued.Add(await store.EnqueueAsync(transaction, queue, "line-1", null, null, null, cancellationToken));

            outcome = store.WriteOutcomesAsync([.. claims.Select(claim => OutcomeOf(claim, "complete"))], cancellationToken);
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);
            Assert.False(outcome.IsCompleted);

            enqueued.Add(await store.EnqueueAsync(transaction, queue, "line-2", null, null, null, cancellationToken));
            enqueued.Add(await store.EnqueueAsync(transaction, queue, "line-3", null, null, null, cancellationToken));
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.Equal([true, true, true], await outcome);
        Assert.All(enqueued, result => Assert.Equal(WorkEnqueueStatusEnum.Coalesced, result.Status));

        // Each completion applied its mark: the item is waiting again, its attempts at zero.
        IReadOnlyList<WorkClaim> again = await ConformanceDatabase.ClaimBatchAsync(store, queue, 3, cancellationToken);
        Assert.All(again, claim => Assert.Equal(1, claim.Item.Attempt));
    }

    // The old holder's batch and the new holder's name the pair in opposite orders. A caller's transaction that enqueues
    // both keys holds both items, so that the batches wait for it together; batches that locked in their input's order
    // would then deadlock once it commits. A provider may refuse an old claim from the version of the item that its
    // statement reads, without a lock: the old holder's batch then ends at once.
    [Fact]
    public async Task Two_batches_over_one_reclaimed_pair_in_opposite_orders_both_commit()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        IWorkStore other = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "line-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "line-2", null, cancellationToken);
        IReadOnlyList<WorkClaim> old = await ConformanceDatabase.ClaimBatchAsync(store, queue, 2, cancellationToken);

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        IReadOnlyList<WorkClaim> current = [.. (await ConformanceDatabase.ClaimBatchAsync(other, queue, 2, cancellationToken))
            .OrderBy(claim => claim.Item.Key, StringComparer.Ordinal)];
        Task<IReadOnlyList<bool>> oldOutcome;
        Task<IReadOnlyList<bool>> currentOutcome;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "line-1", null, null, null, cancellationToken);
            await store.EnqueueAsync(transaction, queue, "line-2", null, null, null, cancellationToken);

            currentOutcome = other.WriteOutcomesAsync(
                [OutcomeOf(current[1], "complete"), OutcomeOf(current[0], "complete")],
                cancellationToken);
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);

            oldOutcome = store.WriteOutcomesAsync(
                [.. old.OrderBy(claim => claim.Item.Key, StringComparer.Ordinal).Select(claim => OutcomeOf(claim, "complete"))],
                cancellationToken);

            using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                Task bothBlocked = _database.WaitUntilBlockedAsync(2, connection, waiting.Token);
                await Task.WhenAny(oldOutcome, bothBlocked);
                await waiting.CancelAsync();
                await Task.WhenAny(bothBlocked);
            }

            Assert.False(currentOutcome.IsCompleted);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.Equal([false, false], await oldOutcome);
        Assert.Equal([true, true], await currentOutcome);
    }

    // The case above with items without a key, which a provider locks in id order, not through a key's protocol. No
    // enqueue reaches such an item, so the caller's transaction holds the pair with an update that changes nothing.
    [Fact]
    public async Task Two_batches_over_one_reclaimed_pair_without_a_key_in_opposite_orders_both_commit()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        IWorkStore store = _database.CreateStore();
        IWorkStore other = _database.CreateStore();

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, null, null, "{}", null, cancellationToken);
            await store.EnqueueAsync(transaction, queue, null, null, "{}", null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        IReadOnlyList<WorkClaim> old = await ConformanceDatabase.ClaimBatchAsync(store, queue, 2, cancellationToken);

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        IReadOnlyList<WorkClaim> current = [.. (await ConformanceDatabase.ClaimBatchAsync(other, queue, 2, cancellationToken))
            .OrderBy(claim => claim.Item.Id)];
        Task<IReadOnlyList<bool>> oldOutcome;
        Task<IReadOnlyList<bool>> currentOutcome;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (DbCommand hold = connection.CreateCommand())
            {
                hold.Transaction = transaction;
                hold.CommandText = "UPDATE moltaro_work_item SET reason = reason WHERE id = @first OR id = @second";
                AddParameter(hold, "@first", current[0].Item.Id);
                AddParameter(hold, "@second", current[1].Item.Id);
                await hold.ExecuteNonQueryAsync(cancellationToken);
            }

            currentOutcome = other.WriteOutcomesAsync(
                [OutcomeOf(current[1], "complete"), OutcomeOf(current[0], "complete")],
                cancellationToken);
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);

            oldOutcome = store.WriteOutcomesAsync(
                [.. old.OrderBy(claim => claim.Item.Id).Select(claim => OutcomeOf(claim, "complete"))],
                cancellationToken);

            using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                Task bothBlocked = _database.WaitUntilBlockedAsync(2, connection, waiting.Token);
                await Task.WhenAny(oldOutcome, bothBlocked);
                await waiting.CancelAsync();
                await Task.WhenAny(bothBlocked);
            }

            Assert.False(currentOutcome.IsCompleted);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.Equal([false, false], await oldOutcome);
        Assert.Equal([true, true], await currentOutcome);
    }

    private static TheoryData<WorkShapeEnum, string> CreateShapesAndWrites()
    {
        var data = new TheoryData<WorkShapeEnum, string>();

        foreach (WorkShapeEnum shape in new[] { WorkShapeEnum.Coalescing, WorkShapeEnum.Log, WorkShapeEnum.Run })
        {
            foreach (string write in Writes)
            {
                data.Add(shape, write);
            }
        }

        return data;
    }

    // The outcome that matches ConformanceDatabase.WriteAsync of the write, with the same values.
    private static WorkOutcome OutcomeOf(WorkClaim claim, string write)
    {
        return write switch
        {
            "complete" => new WorkOutcome(claim, WorkOutcomeKindEnum.Complete),
            "retry" => new WorkOutcome(claim, WorkOutcomeKindEnum.Retry, TimeSpan.FromSeconds(10), "The invoice was locked."),
            "give-up" => new WorkOutcome(claim, WorkOutcomeKindEnum.GiveUp, Reason: "The invoice is gone."),
            "defer" => new WorkOutcome(claim, WorkOutcomeKindEnum.Release, TimeSpan.FromSeconds(10)),
            _ => new WorkOutcome(claim, WorkOutcomeKindEnum.Release),
        };
    }

    // Twins of each write in a scoped queue of the shape, each item in a scope of its own, so that one claim takes them
    // all and each holds a scope row; marked, each is enqueued again while held. The single writes go first, one by one,
    // then the batch in one command, in the order of the claim; each twin of the batch then has the rows of its twin of
    // the single write.
    private async Task AssertSameRowsAsync(
        WorkShapeEnum shape,
        IReadOnlyList<string> writes,
        bool marked,
        CancellationToken cancellationToken)
    {
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();

        foreach (string write in writes)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"single-{write}", $"single-{write}", cancellationToken);
            await _database.EnqueueCommittedAsync(store, queue, $"batch-{write}", $"batch-{write}", cancellationToken);
        }

        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, writes.Count * 2, cancellationToken);

        if (marked)
        {
            foreach (WorkClaim claim in claims)
            {
                WorkEnqueueResult again = await _database.EnqueueCommittedAsync(store, queue, claim.Item.Key!, claim.Item.Scope, cancellationToken);
                Assert.Equal(WorkEnqueueStatusEnum.Coalesced, again.Status);
            }
        }

        Dictionary<string, WorkClaim> byKey = claims.ToDictionary(claim => claim.Item.Key!);

        foreach (string write in writes)
        {
            Assert.True(await ConformanceDatabase.WriteAsync(store, byKey[$"single-{write}"], write, cancellationToken));
        }

        WorkOutcome[] outcomes =
        [
            .. claims
                .Where(claim => claim.Item.Key!.StartsWith("batch-", StringComparison.Ordinal))
                .Select(claim => OutcomeOf(claim, claim.Item.Key!["batch-".Length..])),
        ];

        Assert.Equal(Enumerable.Repeat(true, writes.Count), await store.WriteOutcomesAsync(outcomes, cancellationToken));

        foreach (string write in writes)
        {
            ItemRows? single = await ReadRowsAsync(queue, byKey[$"single-{write}"].Item.Id, cancellationToken);
            ItemRows? batch = await ReadRowsAsync(queue, byKey[$"batch-{write}"].Item.Id, cancellationToken);

            Assert.Equal(single is null, batch is null);

            if (single is not null)
            {
                Assert.Equal(single with { DueAt = default }, batch! with { DueAt = default });
                Assert.InRange((batch.DueAt - single.DueAt).Duration(), TimeSpan.Zero, DueTolerance);
            }
        }
    }

    // The row of an item as another connection sees it, with its report and its scope row; null once the item is
    // deleted.
    private async Task<ItemRows?> ReadRowsAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        ItemRows rows;

        await using (DbCommand read = connection.CreateCommand())
        {
            read.CommandText = "SELECT state, attempts, reason, active_key, again_due_at, lease_until, finished_at, fence, due_at "
                + "FROM moltaro_work_item WHERE id = @id";
            AddParameter(read, "@id", itemId);
            await using DbDataReader reader = await read.ExecuteReaderAsync(cancellationToken);

            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            rows = new ItemRows(
                State: Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                Attempts: Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
                Reason: reader.IsDBNull(2) ? null : reader.GetString(2),
                HasActiveKey: !reader.IsDBNull(3),
                HasMark: !reader.IsDBNull(4),
                Leased: !reader.IsDBNull(5),
                Finished: !reader.IsDBNull(6),
                Fence: Convert.ToInt64(reader.GetValue(7), CultureInfo.InvariantCulture),
                DueAt: reader.GetDateTime(8),
                ReportFence: null,
                ScopeRows: 0);
        }

        await using (DbCommand report = connection.CreateCommand())
        {
            report.CommandText = "SELECT fence FROM moltaro_work_report WHERE item_id = @id";
            AddParameter(report, "@id", itemId);
            object? fence = await report.ExecuteScalarAsync(cancellationToken);
            rows = rows with { ReportFence = fence is null ? null : Convert.ToInt64(fence, CultureInfo.InvariantCulture) };
        }

        await using (DbCommand scope = connection.CreateCommand())
        {
            scope.CommandText = "SELECT COUNT(*) FROM moltaro_work_scope WHERE queue = @queue AND item_id = @id";
            AddParameter(scope, "@queue", queue.Name);
            AddParameter(scope, "@id", itemId);
            object? count = await scope.ExecuteScalarAsync(cancellationToken);
            rows = rows with { ScopeRows = Convert.ToInt32(count, CultureInfo.InvariantCulture) };
        }

        return rows;
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    // What a case compares of an item: its row, without the columns that only its identity or the instant of a write
    // sets, the fence of its report, if it has one, and the count of its scope rows.
    private sealed record ItemRows(
        int State,
        int Attempts,
        string? Reason,
        bool HasActiveKey,
        bool HasMark,
        bool Leased,
        bool Finished,
        long Fence,
        DateTime DueAt,
        long? ReportFence,
        int ScopeRows);
}
