using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Conformance;

// Scopes (rule 10 of concept section 3, D9, WorkShapeEnum.Coalescing and the remarks of WorkWorker.RunAsync): in a
// scoped queue no item is claimed while another item of its scope is held, also under concurrent claimers, which never
// fail with a deadlock, and a claim that races another transaction for a free scope leaves its item out only if that
// transaction committed, keeping no item beyond its count and one more locked while it waits for that transaction; a
// due item that a transaction locks holds back its scope at no statement of a worker until that transaction ends; a
// claim takes at most one item per scope, leaves out the waiting items of a held scope and the repeated items of a free
// one before it counts, and reports more claimable work only of a free scope; items without a scope are not serialized;
// an item keeps the scope of the enqueue that added it; a scope row exists exactly while an item of its scope is held
// and names that item; and the next claimable time leaves out a waiting item whose scope is held, so that a worker
// starts an item of another scope at its due time, sends no statement for an item behind a held scope, and starts the
// next item of a scope once its hold ended. The next due time that a claim says leaves out a waiting item of a held
// scope as well, the scopes that this claim took included.
//
// The scope rows are read with the same SQL in every provider, as an application reads the tables; the race
// inserts its row with the same SQL as well.
public abstract class ScopesConformance
{
    // The lease of a claim that holds a scope while a case moves the database's clock: no move of a case ends it, so the
    // claim keeps its item and its scope.
    private static readonly TimeSpan LongLease = TimeSpan.FromHours(1);

    private readonly ConformanceDatabase _database;

    protected ScopesConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task No_item_is_claimed_while_another_item_of_its_scope_is_held()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);

        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Empty((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.True(await store.CompleteAsync(null, first, cancellationToken));
        WorkClaim second = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.NotEqual(first.Item.Id, second.Item.Id);
        Assert.Equal("customer-7", second.Item.Scope);
    }

    // Nothing is completed and no lease ends, so every claim returned is held at the same time.
    [Fact]
    public async Task Concurrent_claimers_never_hold_two_items_of_one_scope_at_once()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();

        for (int customer = 1; customer <= 4; customer++)
        {
            for (int invoice = 1; invoice <= 5; invoice++)
            {
                await _database.EnqueueCommittedAsync(
                    store,
                    queue,
                    $"invoice-{customer}-{invoice}",
                    $"customer-{customer}",
                    cancellationToken);
            }
        }

        WorkClaimResult[] batches = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(
                _ => _database.CreateStore().ClaimAsync(queue, 5, ConformanceDatabase.Lease, cancellationToken)));

        string?[] heldScopes = batches.SelectMany(batch => batch.Claims).Select(claim => claim.Item.Scope).ToArray();
        Assert.NotEmpty(heldScopes);
        Assert.Equal(heldScopes.Length, heldScopes.Distinct().Count());
    }

    // Each claimer has a store of its own, as the workers of several processes do, and claims and completes until a claim
    // finds nothing; the completions free scopes while other claims run, so claims race for the scopes they free. A
    // claimer marks a scope free in the case's own record before it completes the item, so that a claim of the scope's
    // next item, which can come only after that completion committed, never finds it marked: a scope found marked was
    // held twice at once. A claim that failed, a deadlock among them, fails the case.
    [Fact]
    public async Task Claimers_that_claim_and_complete_at_once_over_many_scopes_never_hold_two_items_of_one_scope_and_never_deadlock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        var enqueuedIds = new List<long>();

        for (int customer = 1; customer <= 8; customer++)
        {
            for (int invoice = 1; invoice <= 6; invoice++)
            {
                WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(
                    store,
                    queue,
                    $"invoice-{customer}-{invoice}",
                    $"customer-{customer}",
                    cancellationToken);
                enqueuedIds.Add(enqueued.ItemId);
            }
        }

        var held = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var heldTwice = new ConcurrentQueue<string>();
        var completedIds = new ConcurrentQueue<long>();

        async Task ClaimAndCompleteAsync(IWorkStore claimer)
        {
            while (true)
            {
                IReadOnlyList<WorkClaim> batch = (await claimer.ClaimAsync(queue, 3, ConformanceDatabase.Lease, cancellationToken)).Claims;

                if (batch.Count == 0)
                {
                    return;
                }

                foreach (WorkClaim claim in batch)
                {
                    if (!held.TryAdd(claim.Item.Scope!, claim.Item.Id))
                    {
                        heldTwice.Enqueue(claim.Item.Scope!);
                    }
                }

                foreach (WorkClaim claim in batch)
                {
                    held.TryRemove(claim.Item.Scope!, out _);
                    Assert.True(await claimer.CompleteAsync(null, claim, cancellationToken));
                    completedIds.Enqueue(claim.Item.Id);
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ClaimAndCompleteAsync(_database.CreateStore())));

        Assert.Empty(heldTwice);
        Assert.Equal(enqueuedIds.Order(), completedIds.Order());
        Assert.Empty(await ReadScopeRowsAsync(queue, cancellationToken));
    }

    // The first item of each scope, by its due time, is taken; the second of each waits for the end of that hold.
    [Fact]
    public async Task A_batch_takes_at_most_one_item_per_scope_and_items_of_several_scopes_together()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();

        for (int customer = 1; customer <= 3; customer++)
        {
            for (int invoice = 1; invoice <= 2; invoice++)
            {
                await _database.EnqueueCommittedAsync(
                    store,
                    queue,
                    $"invoice-{customer}-{invoice}",
                    $"customer-{customer}",
                    cancellationToken);
            }
        }

        WorkClaimResult claimed = await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken);

        Assert.Equal(["invoice-1-1", "invoice-2-1", "invoice-3-1"], claimed.Claims.Select(claim => claim.Item.Key).Order());
        Assert.Equal(["customer-1", "customer-2", "customer-3"], claimed.Claims.Select(claim => claim.Item.Scope).Order());
        Assert.False(claimed.MoreClaimable);
    }

    // The held scope's five waiting items are due before the item of the other scope, and the batch holds two: they are
    // left out before the claim counts, so they do not fill it.
    [Fact]
    public async Task A_held_scope_keeps_no_item_of_another_scope_from_being_claimed_even_when_more_of_its_items_than_a_batch_holds_are_due_earlier()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-held", "customer-7", cancellationToken);
        Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        for (int invoice = 1; invoice <= 5; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-behind-{invoice}", "customer-7", cancellationToken);
        }

        await _database.EnqueueCommittedAsync(store, queue, "invoice-other", "customer-8", cancellationToken);

        WorkClaimResult claimed = await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken);

        Assert.Equal("invoice-other", Assert.Single(claimed.Claims).Item.Key);
        Assert.False(claimed.MoreClaimable);
    }

    // The free scope's six items are due before the item of the other scope, and the batch holds two: the claim takes
    // the first of the six, and the five behind it are left out before the claim counts, so they neither fill it nor
    // count as more claimable.
    [Fact]
    public async Task A_free_scope_keeps_no_item_of_another_scope_from_being_claimed_even_when_more_of_its_items_than_a_batch_holds_are_due_earlier()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();

        for (int invoice = 1; invoice <= 6; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", "customer-7", cancellationToken);
        }

        await _database.EnqueueCommittedAsync(store, queue, "invoice-other", "customer-8", cancellationToken);

        WorkClaimResult claimed = await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken);

        Assert.Equal(["invoice-1", "invoice-other"], claimed.Claims.Select(claim => claim.Item.Key).Order());
        Assert.False(claimed.MoreClaimable);
    }

    // Three items without a scope are held at once, beside one item of a scope.
    [Fact]
    public async Task Items_without_a_scope_are_not_serialized()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();

        for (int invoice = 1; invoice <= 3; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-unscoped-{invoice}", null, cancellationToken);
        }

        await _database.EnqueueCommittedAsync(store, queue, "invoice-scoped-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-scoped-2", "customer-7", cancellationToken);

        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims;

        Assert.Equal(4, claims.Count);
        Assert.Equal(3, claims.Count(claim => claim.Item.Scope is null));
        Assert.Equal("invoice-scoped-1", Assert.Single(claims, claim => claim.Item.Scope is not null).Item.Key);
    }

    // The item whose lease ended is taken again with the scope row that names it; the other item of its scope, due
    // since, stays waiting.
    [Fact]
    public async Task When_a_held_items_lease_ends_that_item_and_no_other_of_its_scope_is_claimed()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        WorkClaimResult again = await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken);

        WorkClaim taken = Assert.Single(again.Claims);
        Assert.Equal(first.Item.Id, taken.Item.Id);
        Assert.Equal(2, taken.Item.Attempt);
        Assert.True(taken.Fence > first.Fence);
        Assert.False(again.MoreClaimable);
        Assert.Equal([("customer-7", first.Item.Id)], await ReadScopeRowsAsync(queue, cancellationToken));
    }

    // Rule 10: a scope serializes, it does not order. The retry ends the hold, and the item waits for its backoff while
    // the next item of its scope runs.
    [Fact]
    public async Task An_item_waiting_for_a_retry_lets_the_next_item_of_its_scope_be_claimed_first()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-1", first.Item.Key);

        Assert.True(await store.RetryAsync(null, first, TimeSpan.FromSeconds(10), "The import was locked.", cancellationToken));
        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-2", next.Item.Key);

        // The retried item is due once the backoff passed, but its scope is held until the next item completes.
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(10), cancellationToken);
        Assert.Empty((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.True(await store.CompleteAsync(null, next, cancellationToken));
        WorkClaim retried = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(first.Item.Id, retried.Item.Id);
        Assert.Equal(2, retried.Item.Attempt);
    }

    // The claim takes the first item of the free scope; what it leaves is an item of the held scope and one of the
    // scope it took, neither of which a larger count would have taken.
    [Fact]
    public async Task A_claim_that_leaves_only_items_of_a_held_scope_or_of_a_scope_it_took_reports_no_more_claimable()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-held", "customer-7", cancellationToken);
        Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-behind", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-taken", "customer-8", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-after", "customer-8", cancellationToken);

        WorkClaimResult claimed = await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken);

        Assert.Equal("invoice-taken", Assert.Single(claimed.Claims).Item.Key);
        Assert.False(claimed.MoreClaimable);
    }

    // customer-1 has x, due now, and y, due in 20 seconds; customer-2 is held by an earlier claim, and its item h
    // waits, due in 10 seconds; customer-3 has z, due in 40 seconds. The claim takes x, and its next due time is z's:
    // without the check of the held scopes it would be h's, and without the scopes that the claim took, y's.
    [Fact]
    public async Task A_scoped_claim_counts_no_item_of_a_held_scope_or_of_a_scope_it_took()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await HoldScopeAsync(store, queue, "customer-2", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-x", "customer-1", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-y", "customer-1", TimeSpan.FromSeconds(20), cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-h", "customer-2", TimeSpan.FromSeconds(10), cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-z", "customer-3", TimeSpan.FromSeconds(40), cancellationToken);

        WorkClaimResult claimed = await store.ClaimAsync(queue, 5, ConformanceDatabase.Lease, cancellationToken);

        Assert.Equal("invoice-x", Assert.Single(claimed.Claims).Item.Key);
        Assert.InRange(claimed.UntilDue!.Value, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task A_claim_that_leaves_an_item_of_a_free_scope_reports_more_claimable()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-8", cancellationToken);

        WorkClaimResult claimed = await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken);

        Assert.Equal("invoice-1", Assert.Single(claimed.Claims).Item.Key);
        Assert.True(claimed.MoreClaimable);
    }

    // Two claims that race for one free scope. The open transaction inserts the scope's row, naming another item of the
    // scope, as a claim does that found the scope free first, chose that item and has not committed yet; a claim that
    // chose the contested item itself would hold it locked, and the claim under test would skip it. The claim under test
    // found the scope free as well, because its statement does not see that row: its insert of the row waits for that
    // transaction, then leaves its item of the scope out if the transaction committed, with no unique violation, and
    // takes it if the transaction rolled back. The item of the other scope is taken either way.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_claim_whose_scope_row_another_transaction_inserts_first_waits_for_it_and_leaves_its_item_out_only_if_it_committed(bool commit)
    {

        WorkClaimResult claimed = await ClaimBehindAnOpenScopeRowAsync(10, commit, TestContext.Current.CancellationToken);

        string[] expected = commit ? ["invoice-2"] : ["invoice-1", "invoice-2"];
        Assert.Equal(expected, claimed.Claims.Select(claim => claim.Item.Key).Order());
        Assert.False(claimed.MoreClaimable);
    }

    // A claim of one takes the contested item and reads the other scope's item beyond it. Lost to the other transaction,
    // the contested item is left out, and the claim, which took fewer than it asked for, reports no more claimable work,
    // although it read an item beyond its count.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_claim_of_one_that_loses_the_race_for_its_scope_takes_nothing_and_reports_no_more_claimable(bool commit)
    {

        WorkClaimResult claimed = await ClaimBehindAnOpenScopeRowAsync(1, commit, TestContext.Current.CancellationToken);

        if (commit)
        {
            Assert.Empty(claimed.Claims);
            Assert.False(claimed.MoreClaimable);
        }
        else
        {
            Assert.Equal("invoice-1", Assert.Single(claimed.Claims).Item.Key);
            Assert.True(claimed.MoreClaimable);
        }
    }

    // The race above, with a claim of one and a third item of a third scope. The claim under test locks the contested
    // item, which it takes, and the item of the other scope, which it reads beyond its count, and waits for the open
    // transaction's scope row. Meanwhile a claim of another store skips both and takes the third item, which the waiting
    // claim does not keep locked. Once the transaction rolled back, the waiting claim takes the contested item and
    // reports more claimable.
    [Fact]
    public async Task A_scoped_claim_that_waits_for_a_scope_row_keeps_no_item_beyond_its_count_and_one_more_locked()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult contested = await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-8", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-3", "customer-9", cancellationToken);
        Task<WorkClaimResult> claiming;
        WorkClaimResult other;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await InsertScopeRowAsync(transaction, queue, "customer-7", contested.ItemId, cancellationToken);

            claiming = store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken);
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);

            other = await _database
                .CreateStore()
                .ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)
                .WaitAsync(ConformanceDatabase.Deadline, cancellationToken);
            Assert.False(claiming.IsCompleted);

            await transaction.RollbackAsync(cancellationToken);
        }

        Assert.Equal("invoice-3", Assert.Single(other.Claims).Item.Key);

        WorkClaimResult claimed = await claiming;
        Assert.Equal("invoice-1", Assert.Single(claimed.Claims).Item.Key);
        Assert.True(claimed.MoreClaimable);
    }

    // The claim inserts the scope row, which names the item it took. The write ends the hold and deletes the row, so the
    // next claim takes the scope's other item, which was due before a retried or released item is again, and inserts its
    // row. The completion of a log item deletes it and that of a run finishes it, each with a statement of its own.
    [Theory]
    [InlineData(WorkShapeEnum.Coalescing, "complete")]
    [InlineData(WorkShapeEnum.Coalescing, "retry")]
    [InlineData(WorkShapeEnum.Coalescing, "give-up")]
    [InlineData(WorkShapeEnum.Coalescing, "release")]
    [InlineData(WorkShapeEnum.Log, "complete")]
    [InlineData(WorkShapeEnum.Run, "complete")]
    public async Task A_write_that_ends_a_hold_deletes_its_scope_row_and_the_next_item_of_the_scope_is_claimed(WorkShapeEnum shape, string write)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal([("customer-7", first.Item.Id)], await ReadScopeRowsAsync(queue, cancellationToken));

        Assert.True(await ConformanceDatabase.WriteAsync(store, first, write, cancellationToken));

        Assert.Empty(await ReadScopeRowsAsync(queue, cancellationToken));
        WorkClaim next = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-2", next.Item.Key);
        Assert.Equal([("customer-7", next.Item.Id)], await ReadScopeRowsAsync(queue, cancellationToken));
    }

    // An enqueue while the item is held marks it to run again; the completion makes it waiting again and ends the
    // hold, and the next claim takes it again as a new count of attempts.
    [Fact]
    public async Task A_completion_that_applies_a_mark_deletes_its_scope_row()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);

        Assert.True(await store.CompleteAsync(null, first, cancellationToken));

        Assert.Empty(await ReadScopeRowsAsync(queue, cancellationToken));
        WorkClaim again = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(first.Item.Id, again.Item.Id);
        Assert.Equal(1, again.Item.Attempt);
        Assert.Equal([("customer-7", first.Item.Id)], await ReadScopeRowsAsync(queue, cancellationToken));
    }

    // A give-up that finds a mark revives the item at once instead of leaving it dead, and ends the hold.
    [Fact]
    public async Task A_give_up_that_revives_its_item_deletes_its_scope_row()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        WorkClaim given = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);

        Assert.True(await store.GiveUpAsync(null, given, "The invoice is gone.", cancellationToken));

        Assert.Empty(await ReadScopeRowsAsync(queue, cancellationToken));
        WorkClaim revived = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(given.Item.Id, revived.Item.Id);
        Assert.Equal(1, revived.Item.Attempt);
    }

    // Rule 5: the item was claimed again after its lease ended; the first claim's write changes nothing, its scope row
    // still names the item, which the current holder holds, and the scope's other item stays waiting.
    [Theory]
    [InlineData("complete")]
    [InlineData("retry")]
    [InlineData("give-up")]
    [InlineData("release")]
    public async Task A_write_with_a_reclaimed_fence_leaves_the_scope_row_of_the_current_holder(string write)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        WorkClaim reclaimed = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        WorkClaim current = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.False(await ConformanceDatabase.WriteAsync(store, reclaimed, write, cancellationToken));

        Assert.Equal([("customer-7", current.Item.Id)], await ReadScopeRowsAsync(queue, cancellationToken));
        Assert.Empty((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.CompleteAsync(null, current, cancellationToken));
    }

    // The waiting item of the held scope is due at once, the item of the other scope in 30 seconds. The next claimable
    // time leaves the first out: none while only it waits, then the other's due time, and zero once the hold ended.
    [Fact]
    public async Task The_next_claimable_time_leaves_out_a_waiting_item_whose_scope_is_held()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-held", "customer-7", cancellationToken);
        WorkClaim held = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-behind", "customer-7", cancellationToken);

        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilClaimable);

        await _database.EnqueueCommittedAsync(store, queue, "invoice-other", "customer-8", TimeSpan.FromSeconds(30), cancellationToken);
        TimeSpan? untilClaimable = (await store.GetNextDueAsync(queue, cancellationToken)).UntilClaimable;
        Assert.InRange(untilClaimable!.Value, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));

        Assert.True(await store.CompleteAsync(null, held, cancellationToken));
        Assert.Equal(TimeSpan.Zero, (await store.GetNextDueAsync(queue, cancellationToken)).UntilClaimable);
    }

    // One name declared twice, as two processes may declare it: a process that declared the queue scoped enqueued an
    // item with a scope, due in 30 seconds, and a process that declares it without scopes looks and claims. Its look
    // counts that item, as its claim, which serializes nothing, takes it once it is due.
    [Fact]
    public async Task The_next_claimable_time_of_a_queue_declared_without_scopes_counts_a_waiting_item_that_carries_a_scope()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue scoped = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        var unscoped = new WorkQueue(scoped.Name, WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, scoped, "invoice-7", "customer-7", TimeSpan.FromSeconds(30), cancellationToken);

        TimeSpan? untilClaimable = (await store.GetNextDueAsync(unscoped, cancellationToken)).UntilClaimable;
        Assert.InRange(untilClaimable!.Value, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));

        await _database.MoveClockAsync(unscoped, TimeSpan.FromSeconds(30), cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(unscoped, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("customer-7", claim.Item.Scope);
    }

    [Theory]
    [InlineData(WorkShapeEnum.Coalescing)]
    [InlineData(WorkShapeEnum.Log)]
    [InlineData(WorkShapeEnum.Run)]
    public async Task An_enqueue_stores_its_scope_with_the_item_it_adds(WorkShapeEnum shape)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();

        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "import-7", "customer-7", cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Added, enqueued.Status);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(enqueued.ItemId, claim.Item.Id);
        Assert.Equal("customer-7", claim.Item.Scope);
    }

    // A later enqueue of the key, with another scope, coalesces into the waiting item and revives the dead one, and
    // changes the scope of neither.
    [Fact]
    public async Task A_coalescing_item_keeps_the_scope_of_the_enqueue_that_added_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult added = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-7", cancellationToken);

        WorkEnqueueResult coalesced = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-8", cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, coalesced.Status);
        Assert.Equal(added.ItemId, coalesced.ItemId);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("customer-7", claim.Item.Scope);
        Assert.True(await store.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken));

        WorkEnqueueResult revived = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", "customer-8", cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, revived.Status);
        Assert.Equal(added.ItemId, revived.ItemId);
        WorkClaim again = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("customer-7", again.Item.Scope);
    }

    // Another store holds the scope's first item, with a lease that the case's move of the database's clock does not
    // end, and the scope's second item is due behind it. The worker's look leaves the second out and waits for the item of
    // the other scope, due in 30 seconds, which starts once both clocks reached its due time.
    [Fact]
    public async Task An_item_of_another_scope_that_falls_due_while_a_held_scopes_item_waits_starts_at_its_due_time()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await HoldScopeAsync(store, queue, "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-behind", "customer-7", cancellationToken);
        DateTime beforeEnqueue = await _database.ReadNowAsync(cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-other", "customer-8", TimeSpan.FromSeconds(30), cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return Task.FromResult(WorkHandlerResult.Completed);
        });

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        await clock.WaitForTimerAsync(start + TimeSpan.FromSeconds(30), cancellationToken);
        TimeSpan elapsed = await _database.ReadNowAsync(cancellationToken) - beforeEnqueue;

        // The deadline is the 30 seconds that the database counted, less the moments between the enqueue and the look.
        // Both fall between the database's two times read around them, so no timer is armed before the 30 seconds less
        // that span.
        Assert.False(clock.IsTimerDueBy(start + TimeSpan.FromSeconds(30) - elapsed - TimeSpan.FromMilliseconds(1)));
        Assert.False(started.Task.IsCompleted);

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(30), cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal("invoice-other", (await started.Task.WaitAsync(cancellationToken)).Key);
    }

    // The worker's one lane takes the scope's first item, and its claim reports no more claimable work, because the
    // second item is of the scope it took, so it hands nothing on. The completion ends the hold, and the worker's own look
    // after it finds the second item claimable: it starts without a signal and without moving a clock.
    [Fact]
    public async Task After_a_completion_the_next_item_of_the_scope_starts_without_waiting_for_an_idle_bound()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));

        await using var worker = ConformanceWorker.Start(client, queue, handler);
        WorkAttemptEndedEventArgs first = await worker.NextAttemptEndedAsync(cancellationToken);
        WorkAttemptEndedEventArgs second = await worker.NextAttemptEndedAsync(cancellationToken);

        Assert.Equal(WorkAttemptOutcomeEnum.Completed, first.Outcome);
        Assert.Equal("invoice-1", first.Item.Key);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, second.Outcome);
        Assert.Equal("invoice-2", second.Item.Key);
        Assert.Equal(0, sets.Value);
        Assert.Equal(start, clock.GetUtcNow());
    }

    // Another store holds the scope's first item, and its second is due behind it. The worker's look leaves the
    // second out, so the worker waits for its signal or its idle bound with no timer that would wake it sooner and sends
    // no statement until then; at the idle bound it looks once and waits again.
    [Fact]
    public async Task An_item_waiting_behind_a_held_scope_costs_no_statement()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await HoldScopeAsync(store, queue, "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-behind", "customer-7", cancellationToken);
        var statements = new StatementCount();
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(_database.CreateStore(statements), signals, clock);
        var options = new WorkWorkerOptions();
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        int idle = statements.Value;

        Assert.False(clock.IsTimerDueBy(start + options.IdleBound - TimeSpan.FromTicks(1)));

        clock.Advance(options.IdleBound);
        await statements.WaitForAsync(idle + 1, cancellationToken);
        await clock.WaitForTimersAsync(1, start + (options.IdleBound * 2), cancellationToken);

        Assert.Equal(idle + 1, statements.Value);
    }

    // The scoped form of the worker's case of a locked due item: an open transaction enqueues the key of the scope's
    // first due item and keeps its row locked, and the scope's second item is due behind it. That first item is the one
    // of its scope that every claim chooses, so no claim takes the second, neither the worker's, which skip the first,
    // nor one of another store. After a second look that returns zero the worker waits for its signal or its idle bound,
    // with no timer that would wake it sooner, so it sends no statement; the commit and its wake start the first item, at
    // the cost of its claim alone.
    [Fact]
    public async Task A_due_item_locked_by_an_open_transaction_holds_back_its_scope_and_costs_no_statement_until_that_transaction_ends()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        WorkEnqueueResult first = await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return release.Task;
        });
        var options = new WorkWorkerOptions();

        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = client.Join(transaction);
        await work.EnqueueAsync(queue, key: "invoice-1", scope: "customer-7", cancellationToken: cancellationToken);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        try
        {
            await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
            int waiting = statements.Value;

            Assert.False(clock.IsTimerDueBy(start + options.IdleBound - TimeSpan.FromTicks(1)));
            Assert.False(started.Task.IsCompleted);
            Assert.Empty((await _database.CreateStore().ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);

            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);

            Assert.Equal(first.ItemId, (await started.Task.WaitAsync(cancellationToken)).Id);
            Assert.Equal(waiting + 1, statements.Value);
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // The stopping worker holds the scope's first item with its one lane, and the other worker has looked, found
    // the scope's second item behind the hold, and waits for its idle bound. The stop's leave hands on the signal that the
    // stopping worker held since it joined; the other worker claims and looks for nothing, because the hold has not
    // ended, and waits again. Only then does the handler complete, after its token was cancelled, and the stopping worker,
    // which claims nothing, hands on after that write: the other worker starts the second item without a clock moved.
    // The handler completes once that look has returned, as the depth it measured shows; completed while the look runs,
    // its write could be found by the look, and the other worker would start the second item without the hand-on.
    [Fact]
    public async Task A_completion_during_a_stop_hands_the_next_item_of_its_scope_on_to_another_worker()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-7", cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var options = new WorkWorkerOptions();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdingHandler = new DelegateHandler(async (_, token) =>
        {
            holding.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
            }

            await complete.Task;

            return WorkHandlerResult.Completed;
        });
        var started = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherHandler = new DelegateHandler((item, _) =>
        {
            started.TrySetResult(item);

            return Task.FromResult(WorkHandlerResult.Completed);
        });
        using var measurements = new WorkMeasurements(queue);

        await using var stopping = ConformanceWorker.Start(new WorkClient(store, signals, clock), queue, holdingHandler, options);
        await holding.Task.WaitAsync(cancellationToken);
        var otherClient = new WorkClient(_database.CreateStore(), signals, clock);
        await using var other = ConformanceWorker.Start(otherClient, queue, otherHandler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        int looks = measurements.Count("moltaro.work.depth");
        Task stop = stopping.StopAsync();

        try
        {
            await measurements.WaitForCountAsync("moltaro.work.depth", looks + 1, cancellationToken);
            Assert.False(started.Task.IsCompleted);
        }
        finally
        {
            // The handler ends also when an assertion failed, so that the stop does not wait for it for ever.
            complete.TrySetResult();
        }

        await stop.WaitAsync(cancellationToken);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await stopping.NextAttemptEndedAsync(cancellationToken)).Outcome);
        Assert.Equal("invoice-2", (await started.Task.WaitAsync(cancellationToken)).Key);
        Assert.Equal(start, clock.GetUtcNow());
    }

    // A store whose statements are counted claims batches of one item of each of ten scopes and ends each hold with one
    // of the four writes, as one worker does: the first batch is completed, the second retried, the third released and
    // the fourth given up. Each batch finds one claimable item of each scope, so each claim takes ten. The claim of a batch
    // is one statement and each write one, as the rule "Statements" of docs/storage.md fixes them.
    [Fact]
    public async Task A_scoped_claim_of_a_batch_costs_one_statement_and_each_write_that_ends_a_hold_one()
    {
        const int batch = 10;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore enqueuing = _database.CreateStore();

        for (int invoice = 1; invoice <= 4; invoice++)
        {
            for (int customer = 1; customer <= batch; customer++)
            {
                await _database.EnqueueCommittedAsync(
                    enqueuing,
                    queue,
                    $"invoice-{customer}-{invoice}",
                    $"customer-{customer}",
                    cancellationToken);
            }
        }

        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        var claimStatements = new List<int>();

        double complete = await ConformanceDatabase.CountPerItemAsync(
            statements,
            await ClaimScopedBatchAsync(statements, claimStatements, store, queue, batch, cancellationToken),
            claim => store.CompleteAsync(null, claim, cancellationToken));
        double retry = await ConformanceDatabase.CountPerItemAsync(
            statements,
            await ClaimScopedBatchAsync(statements, claimStatements, store, queue, batch, cancellationToken),
            claim => store.RetryAsync(null, claim, TimeSpan.FromSeconds(10), "The import was locked.", cancellationToken));
        double release = await ConformanceDatabase.CountPerItemAsync(
            statements,
            await ClaimScopedBatchAsync(statements, claimStatements, store, queue, batch, cancellationToken),
            claim => store.ReleaseAsync(null, claim, TimeSpan.Zero, cancellationToken));
        double giveUp = await ConformanceDatabase.CountPerItemAsync(
            statements,
            await ClaimScopedBatchAsync(statements, claimStatements, store, queue, batch, cancellationToken),
            claim => store.GiveUpAsync(null, claim, "The file is gone.", cancellationToken));

        Assert.Equal([1, 1, 1, 1], claimStatements);
        Assert.Equal(1, complete);
        Assert.Equal(1, retry);
        Assert.Equal(1, release);
        Assert.Equal(1, giveUp);
    }

    // Has another store claim an item of the scope with a lease that no move of a case's clock ends, so that the scope is
    // held while the case runs.
    private async Task HoldScopeAsync(IWorkStore store, WorkQueue queue, string scope, CancellationToken cancellationToken)
    {
        await _database.EnqueueCommittedAsync(store, queue, "invoice-held", scope, cancellationToken);
        WorkClaim held = Assert.Single((await _database.CreateStore().ClaimAsync(queue, 1, LongLease, cancellationToken)).Claims);
        Assert.Equal("invoice-held", held.Item.Key);
    }

    // invoice-1 of customer-7 is due first and invoice-2 of customer-8 after it; invoice-3 of customer-7 is due last, so
    // the claim under test chooses invoice-1 of its scope. An open transaction inserts the row of customer-7, naming
    // invoice-3; the claim of count starts, and once it waits for that row the transaction commits or rolls back.
    private async Task<WorkClaimResult> ClaimBehindAnOpenScopeRowAsync(int count, bool commit, CancellationToken cancellationToken)
    {
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-8", cancellationToken);
        WorkEnqueueResult rival = await _database.EnqueueCommittedAsync(store, queue, "invoice-3", "customer-7", cancellationToken);
        Task<WorkClaimResult> claiming;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await InsertScopeRowAsync(transaction, queue, "customer-7", rival.ItemId, cancellationToken);

            claiming = store.ClaimAsync(queue, count, ConformanceDatabase.Lease, cancellationToken);

            await _database.WaitUntilBlockedAsync(connection, cancellationToken);

            Assert.False(claiming.IsCompleted);

            if (commit)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        return await claiming;
    }

    // Inserts the row of the scope in the transaction, which keeps it uncommitted, as a claim does that found the scope
    // free first and has not committed yet.
    private static async Task InsertScopeRowAsync(
        DbTransaction transaction,
        WorkQueue queue,
        string scope,
        long itemId,
        CancellationToken cancellationToken)
    {
        await using DbCommand insert = transaction.Connection!.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO moltaro_work_scope (queue, scope, item_id) VALUES (@queue, @scope, @item)";
        DbParameter name = insert.CreateParameter();
        name.ParameterName = "@queue";
        name.Value = queue.Name;
        insert.Parameters.Add(name);
        DbParameter scopeName = insert.CreateParameter();
        scopeName.ParameterName = "@scope";
        scopeName.Value = scope;
        insert.Parameters.Add(scopeName);
        DbParameter item = insert.CreateParameter();
        item.ParameterName = "@item";
        item.Value = itemId;
        insert.Parameters.Add(item);

        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    // The scope rows of the queue, by scope: the scope and the id of the item each names.
    private async Task<List<(string Scope, long ItemId)>> ReadScopeRowsAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbCommand read = connection.CreateCommand();
        read.CommandText = "SELECT scope, item_id FROM moltaro_work_scope WHERE queue = @queue";
        DbParameter name = read.CreateParameter();
        name.ParameterName = "@queue";
        name.Value = queue.Name;
        read.Parameters.Add(name);

        await using DbDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
        var rows = new List<(string Scope, long ItemId)>();

        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetString(0), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)));
        }

        return [.. rows.OrderBy(row => row.Scope, StringComparer.Ordinal)];
    }

    // Claims a batch, which takes the count it asks for, one item of each scope, and adds the statements it sent to
    // sent.
    private static async Task<IReadOnlyList<WorkClaim>> ClaimScopedBatchAsync(
        StatementCount statements,
        List<int> sent,
        IWorkStore store,
        WorkQueue queue,
        int batch,
        CancellationToken cancellationToken)
    {
        int before = statements.Value;
        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, batch, cancellationToken);

        Assert.Equal(batch, claims.Select(claim => claim.Item.Scope).Distinct().Count());
        sent.Add(statements.Value - before);

        return claims;
    }
}
