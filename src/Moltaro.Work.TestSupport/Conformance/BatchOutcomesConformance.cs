using System.Data.Common;
using System.Globalization;

namespace Moltaro.Work.TestSupport.Conformance;

// The outcomes of a batch (D18 and the remarks of IWorkStore.WriteOutcomesAsync): one command writes the
// outcomes of a batch of any size and any mix of kinds; each outcome leaves the rows that its single write leaves, the
// item's, its report's and its scope's, also for a coalescing item marked to run again, and its reason reaches the item
// whole, whatever its characters, also in the largest batch, of 1,000 outcomes with reasons of 4,000 characters; each
// is fenced on its own, so that a claim whose fence no longer holds is refused while the others are written, and an
// old holder's batch after a takeover changes nothing; and the command locks in key order, never in its input's, so
// that it and a caller's transaction that enqueues its keys in key order both commit, and so do two batches over the
// same items in opposite orders, with a key or without.
//
// A case writes twins: two items of one shape, claimed together, one written by its single write and the other by
// the batch, each named by its key. The rows are read with the same SQL in every provider, as an application reads the
// tables, except whether an item holds its key, which each provider's schema records in its own way.
public abstract class BatchOutcomesConformance
{
    // The writes of ConformanceDatabase.WriteAsync, each of which an outcome of the batch matches with the same values.
    private static readonly string[] Writes = ["complete", "retry", "give-up", "release", "defer"];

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

    [Fact]
    public async Task The_outcome_command_sees_its_retry_and_its_dead_report()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "retry", null, token);
        await _database.EnqueueCommittedAsync(store, queue, "dead", null, token);
        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, 2, token);
        TimeSpan delay = TimeSpan.FromMinutes(2);
        WorkOutcomeResult result = await store.WriteOutcomesAsync(
            [new WorkOutcome(claims[0], WorkOutcomeKindEnum.Retry, delay, "later"),
             new WorkOutcome(claims[1], WorkOutcomeKindEnum.GiveUp, Reason: "invalid")], token);

        Assert.Equal([true, true], result.Written);
        Assert.True(result.ReportDue);
        Assert.InRange(result.UntilDue!.Value, TimeSpan.FromTicks(1), delay);
    }

    [Theory]
    [InlineData(WorkShapeEnum.Coalescing)]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task One_completion_returns_the_work_it_unblocked_only_if_its_fence_holds(WorkShapeEnum shape)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "first", "scope", token);
        WorkClaim old = Assert.Single(await ConformanceDatabase.ClaimBatchAsync(store, queue, 1, token));
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), token);
        WorkClaim current = Assert.Single(await ConformanceDatabase.ClaimBatchAsync(store, queue, 1, token));
        await _database.EnqueueCommittedAsync(store, queue, "next", "scope", token);
        await _database.EnqueueDeadAsync(store, queue, "dead", token);

        var requests = new StatementCount();
        IWorkStore writer = _database.CreateStore(requests);
        WorkOutcomeResult refused = await writer.WriteOutcomesAsync([new WorkOutcome(old, WorkOutcomeKindEnum.Complete)], token);
        Assert.Equal([false], refused.Written);
        Assert.Null(refused.UntilDue);
        Assert.True(refused.ReportDue);
        Assert.Equal(1, requests.Requests);

        WorkOutcomeResult applied = await writer.WriteOutcomesAsync([new WorkOutcome(current, WorkOutcomeKindEnum.Complete)], token);
        Assert.Equal([true], applied.Written);
        Assert.Equal(TimeSpan.Zero, applied.UntilDue);
        Assert.True(applied.ReportDue);
        Assert.Equal(2, requests.Requests);
    }

    [Theory]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task A_single_completion_without_a_key_is_fenced_and_leaves_no_waiting_item(WorkShapeEnum shape)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();
        await using (DbConnection connection = await _database.OpenConnectionAsync(token))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(token);
            await store.EnqueueAsync(transaction, queue, null, null, "{}", null, token);
            await transaction.CommitAsync(token);
        }

        WorkClaim claim = Assert.Single(await ConformanceDatabase.ClaimBatchAsync(store, queue, 1, token));
        var outcome = new WorkOutcome(claim, WorkOutcomeKindEnum.Complete);
        WorkOutcomeResult result = await store.WriteOutcomesAsync([outcome], token);

        Assert.Equal([true], result.Written);
        Assert.Null(result.UntilDue);
        Assert.False(result.ReportDue);
        Assert.Equal([false], (await store.WriteOutcomesAsync([outcome], token)).Written);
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

        WorkOutcomeResult written = await _database.CreateStore(statements).WriteOutcomesAsync(outcomes, cancellationToken);

        Assert.Equal(Enumerable.Repeat(true, count), written.Written);
        Assert.Equal(1, statements.Value);
    }

    // Reasons that a list of text may lose or change on its way to the database: the control character U+0001, the
    // noncharacter U+FFFF, the line break CR LF, and all of them among words with a character outside the Basic
    // Multilingual Plane. Each is written by a retry and by a give-up.
    [Fact]
    public async Task Reasons_holding_U0001_UFFFF_and_CR_LF_leave_the_rows_of_their_single_writes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string[] reasons = ["\u0001", "\uFFFF", "\r\n", "The invoice\u0001was\uFFFFlocked.\r\nAgain \U0001F600"];

        await AssertSameReasonsAsync(
            [.. reasons.SelectMany(reason => new[] { (WorkOutcomeKindEnum.Retry, reason), (WorkOutcomeKindEnum.GiveUp, reason) })],
            cancellationToken);
    }

    // The largest batch, 1,000 outcomes, each with a reason of its own of 4,000 characters, the most that a reason holds,
    // made of the characters of the case above. They are give-ups.
    [Fact]
    public async Task A_batch_of_1000_outcomes_with_reasons_of_4000_characters_leaves_the_rows_of_their_single_writes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        await AssertSameReasonsAsync(
            [.. Enumerable.Range(0, 1000).Select(position => (WorkOutcomeKindEnum.GiveUp, LongReason(position)))],
            cancellationToken);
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

        WorkOutcomeResult written = await store.WriteOutcomesAsync(
            [.. claims.Select(claim => OutcomeOf(claim, "complete"))],
            cancellationToken);

        Assert.Equal(claims.Select(claim => claim != reclaimed), written.Written);

        // The completed coalescing items are deleted, and the new holder still holds its item.
        Dictionary<long, ItemRows> rows = await ReadRowsAsync(queue, cancellationToken);

        foreach (WorkClaim claim in claims.Where(claim => claim != reclaimed))
        {
            Assert.Null(rows.GetValueOrDefault(claim.Item.Id));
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

        WorkOutcomeResult written = await store.WriteOutcomesAsync(
            [OutcomeOf(old[0], "complete"), OutcomeOf(old[1], "give-up")],
            cancellationToken);

        Assert.Equal([false, false], written.Written);
        Dictionary<long, ItemRows> read = await ReadRowsAsync(queue, cancellationToken);

        foreach (WorkClaim claim in current)
        {
            ItemRows rows = read[claim.Item.Id];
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
        Task<WorkOutcomeResult> outcome;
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

        Assert.Equal([true, true, true], (await outcome).Written);
        Assert.All(enqueued, result => Assert.Equal(WorkEnqueueStatusEnum.Coalesced, result.Status));

        // Each completion applied its mark: the item is waiting again, its attempts at zero.
        IReadOnlyList<WorkClaim> again = await ConformanceDatabase.ClaimBatchAsync(store, queue, 3, cancellationToken);
        Assert.All(again, claim => Assert.Equal(1, claim.Item.Attempt));
    }

    // The old holder's batch and the new holder's name the pair in opposite orders. A caller's transaction that enqueues
    // both keys holds both items, so that the batches wait for it together; batches that locked in their input's order
    // would then deadlock once it commits.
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
        Task<WorkOutcomeResult> oldOutcome;
        Task<WorkOutcomeResult> currentOutcome;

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

            await _database.WaitUntilBlockedAsync(2, connection, cancellationToken);
            Assert.False(oldOutcome.IsCompleted);
            Assert.False(currentOutcome.IsCompleted);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.Equal([false, false], (await oldOutcome).Written);
        Assert.Equal([true, true], (await currentOutcome).Written);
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
        Task<WorkOutcomeResult> oldOutcome;
        Task<WorkOutcomeResult> currentOutcome;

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

            await _database.WaitUntilBlockedAsync(2, connection, cancellationToken);
            Assert.False(oldOutcome.IsCompleted);
            Assert.False(currentOutcome.IsCompleted);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.Equal([false, false], (await oldOutcome).Written);
        Assert.Equal([true, true], (await currentOutcome).Written);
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
            "retry" => new WorkOutcome(claim, WorkOutcomeKindEnum.Retry, ConformanceDatabase.WriteDelay, "The invoice was locked."),
            "give-up" => new WorkOutcome(claim, WorkOutcomeKindEnum.GiveUp, Reason: "The invoice is gone."),
            "defer" => new WorkOutcome(claim, WorkOutcomeKindEnum.Release, ConformanceDatabase.WriteDelay),
            _ => new WorkOutcome(claim, WorkOutcomeKindEnum.Release),
        };
    }

    // Twins of each write in a scoped queue of the shape, each item in a scope of its own, so that one claim takes them
    // all and each holds a scope row; marked, each is enqueued again while held. The single writes go first, one by one,
    // then the batch in one command, in the order of the claim; each twin of the batch then has the rows of its twin of
    // the single write. Every write of the case, the enqueues among them, falls between the database's two times read
    // around them, which bound how far apart the due times of twins are.
    private async Task AssertSameRowsAsync(
        WorkShapeEnum shape,
        IReadOnlyList<string> writes,
        bool marked,
        CancellationToken cancellationToken)
    {
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        DateTime start = await _database.ReadNowAsync(cancellationToken);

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

        Assert.Equal(Enumerable.Repeat(true, writes.Count), (await store.WriteOutcomesAsync(outcomes, cancellationToken)).Written);
        TimeSpan span = await _database.ReadNowAsync(cancellationToken) - start;
        Dictionary<long, ItemRows> rows = await ReadRowsAsync(queue, cancellationToken);

        foreach (string write in writes)
        {
            AssertSameRows(rows, byKey[$"single-{write}"].Item.Id, byKey[$"batch-{write}"].Item.Id, span);
        }
    }

    // Twins in a log queue, one pair per outcome, each named by its key and enqueued one after the other, all in one
    // transaction, so that their due times are a moment apart. The claims take at most 1,000 items each, so the twins
    // are claimed in two. The single writes go first, one by one, then the batch in one command, in the order of the
    // outcomes; each twin of the batch then has the rows of its twin of the single write, its reason whole, their due
    // times bounded as in AssertSameRowsAsync.
    private async Task AssertSameReasonsAsync(
        IReadOnlyList<(WorkOutcomeKindEnum Kind, string Reason)> twins,
        CancellationToken cancellationToken)
    {
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        IWorkStore store = _database.CreateStore();
        DateTime start = await _database.ReadNowAsync(cancellationToken);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            for (int position = 0; position < twins.Count; position++)
            {
                await store.EnqueueAsync(transaction, queue, $"single-{position}", null, "{}", null, cancellationToken);
                await store.EnqueueAsync(transaction, queue, $"batch-{position}", null, "{}", null, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        WorkClaim[] claims =
        [
            .. await ConformanceDatabase.ClaimBatchAsync(store, queue, twins.Count, cancellationToken),
            .. await ConformanceDatabase.ClaimBatchAsync(store, queue, twins.Count, cancellationToken),
        ];
        Dictionary<string, WorkClaim> byKey = claims.ToDictionary(claim => claim.Item.Key!);
        var outcomes = new WorkOutcome[twins.Count];

        for (int position = 0; position < twins.Count; position++)
        {
            (WorkOutcomeKindEnum kind, string reason) = twins[position];
            WorkClaim single = byKey[$"single-{position}"];
            WorkClaim batch = byKey[$"batch-{position}"];

            if (kind == WorkOutcomeKindEnum.Retry)
            {
                Assert.True(await store.RetryAsync(null, single, ConformanceDatabase.WriteDelay, reason, cancellationToken));
                outcomes[position] = new WorkOutcome(batch, kind, ConformanceDatabase.WriteDelay, reason);
            }
            else
            {
                Assert.True(await store.GiveUpAsync(null, single, reason, cancellationToken));
                outcomes[position] = new WorkOutcome(batch, kind, Reason: reason);
            }
        }

        var statements = new StatementCount();

        WorkOutcomeResult written = await _database.CreateStore(statements).WriteOutcomesAsync(outcomes, cancellationToken);

        Assert.Equal(Enumerable.Repeat(true, twins.Count), written.Written);
        Assert.Equal(1, statements.Value);
        TimeSpan span = await _database.ReadNowAsync(cancellationToken) - start;
        Dictionary<long, ItemRows> rows = await ReadRowsAsync(queue, cancellationToken);

        for (int position = 0; position < twins.Count; position++)
        {
            long batchId = byKey[$"batch-{position}"].Item.Id;

            AssertSameRows(rows, byKey[$"single-{position}"].Item.Id, batchId, span);
            Assert.Equal(twins[position].Reason, rows[batchId].Reason);
        }
    }

    // The twin of the batch has the rows of its twin of the single write: both deleted, or both rows the same, their due
    // times at most span apart. A due time is the database's now of the write that set it, an enqueue's or an outcome's,
    // plus the same delay in both twins, and every write of the case falls within span. A dropped delay is off by
    // ConformanceDatabase.WriteDelay, an hour, far longer than any run of a case, so it fails however long the writes
    // take.
    private static void AssertSameRows(Dictionary<long, ItemRows> rows, long singleId, long batchId, TimeSpan span)
    {
        ItemRows? single = rows.GetValueOrDefault(singleId);
        ItemRows? batch = rows.GetValueOrDefault(batchId);

        Assert.Equal(single is null, batch is null);

        if (single is not null)
        {
            Assert.Equal(single with { DueAt = default }, batch! with { DueAt = default });
            Assert.InRange((batch.DueAt - single.DueAt).Duration(), TimeSpan.Zero, span);
        }
    }

    // A reason of 4,000 characters, as many as a reason holds, of its own by the position at its start: the characters
    // of the reasons of the case of U+0001, U+FFFF and CR LF, the pair of the character outside the Basic Multilingual
    // Plane whole at its end.
    private static string LongReason(int position)
    {
        string reason = position.ToString("D3", CultureInfo.InvariantCulture)
            + string.Concat(Enumerable.Repeat("\u0001\uFFFF\r\n\U0001F600a", 571));
        Assert.Equal(4000, reason.Length);

        return reason;
    }

    // The rows of the queue's items as another connection sees them, by id, each with its report and the count of its
    // scope rows; a deleted item has none.
    private async Task<Dictionary<long, ItemRows>> ReadRowsAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        HashSet<long> keyHolders = await _database.ReadKeyHoldersAsync(queue, cancellationToken);
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        var rows = new Dictionary<long, ItemRows>();

        await using (DbCommand read = connection.CreateCommand())
        {
            read.CommandText = "SELECT id, state, attempts, reason, again_due_at, lease_until, finished_at, fence, due_at "
                + "FROM moltaro_work_item WHERE queue = @queue";
            AddParameter(read, "@queue", queue.Name);
            await using DbDataReader reader = await read.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                long id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);

                rows[id] = new ItemRows(
                    State: Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
                    Attempts: Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
                    Reason: reader.IsDBNull(3) ? null : reader.GetString(3),
                    HasActiveKey: keyHolders.Contains(id),
                    HasMark: !reader.IsDBNull(4),
                    Leased: !reader.IsDBNull(5),
                    Finished: !reader.IsDBNull(6),
                    Fence: Convert.ToInt64(reader.GetValue(7), CultureInfo.InvariantCulture),
                    DueAt: reader.GetDateTime(8),
                    ReportFence: null,
                    ScopeRows: 0);
            }
        }

        await using (DbCommand report = connection.CreateCommand())
        {
            report.CommandText = "SELECT item_id, fence FROM moltaro_work_report WHERE queue = @queue";
            AddParameter(report, "@queue", queue.Name);
            await using DbDataReader reader = await report.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                long id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);

                if (rows.TryGetValue(id, out ItemRows? item))
                {
                    rows[id] = item with { ReportFence = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture) };
                }
            }
        }

        await using (DbCommand scope = connection.CreateCommand())
        {
            scope.CommandText = "SELECT item_id FROM moltaro_work_scope WHERE queue = @queue";
            AddParameter(scope, "@queue", queue.Name);
            await using DbDataReader reader = await scope.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                long id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);

                if (rows.TryGetValue(id, out ItemRows? item))
                {
                    rows[id] = item with { ScopeRows = item.ScopeRows + 1 };
                }
            }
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
