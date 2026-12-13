using System.Data.Common;

namespace Moltaro.Work.TestSupport.Conformance;

// Claims, leases and fences (rules 1, 4, 5, 6 and 9 of concept section 3): a committed item is claimable, one enqueued
// with a delay once the database's clock passed it, a claim is exclusive and says whether more is claimable, a claim of
// the most items and a heartbeat of the most claims that the provider contract allows succeed, an enqueue moves a
// waiting item's due time earlier and marks a held one to run once more, a heartbeat keeps a lease, an ended lease
// makes the item claimable again as another attempt and is taken first, only the current holder writes, a transaction
// that locks an item delays its completion but no heartbeat, a completion that waits for such a transaction ends
// cancelled when its token is cancelled and writes nothing (docs/storage.md, "Cancellation"), and the next claimable
// time is the earliest due time or an ended lease, never a lease end to come; a look also counts the waiting items,
// says since when the oldest due one is due, and counts the dead items, exactly up to 10,000 and as 10,001 above. A claim
// also says how long until the earliest waiting item that was not due at its now falls due, counting no due item that a
// transaction locks and waiting for no lock. Every operation of the store called with a token that is already cancelled
// ends cancelled and sends no statement.
public abstract class ClaimsConformance
{
    private readonly ConformanceDatabase _database;

    protected ClaimsConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task A_committed_item_is_claimable()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(enqueued.ItemId, claim.Item.Id);
        Assert.Equal(queue.Name, claim.Item.Queue.Name);
        Assert.Equal("invoice-7", claim.Item.Key);
        Assert.Equal(1, claim.Item.Attempt);
    }

    // The delay is counted from the database's now, so only a move of the database's clock makes the item due.
    [Fact]
    public async Task An_item_enqueued_with_a_delay_is_claimed_only_once_the_database_clock_passed_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, TimeSpan.FromSeconds(30), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(30), cancellationToken);

        Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    // Each claimer has a store of its own, as the workers of several processes do, and claims until it finds nothing.
    [Fact]
    public async Task Many_claimers_at_once_never_return_one_item_twice()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int invoice = 1; invoice <= 40; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        List<WorkClaim>[] claimers = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => ClaimUntilNothingAsync(_database.CreateStore(), queue, cancellationToken)));

        long[] claimedIds = claimers.SelectMany(claims => claims).Select(claim => claim.Item.Id).ToArray();
        Assert.NotEmpty(claimedIds);
        Assert.Equal(claimedIds.Length, claimedIds.Distinct().Count());
    }

    // A claimer stops at its first empty claim. An item it skipped then was locked by another claim, which took it or, for
    // the one a claim reads beyond its count, left it to its claimer's next claim: that claimer took items, so it claims
    // again.
    [Fact]
    public async Task Many_claimers_at_once_together_return_every_item()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        var enqueuedIds = new List<long>();

        for (int invoice = 1; invoice <= 40; invoice++)
        {
            WorkEnqueueResult enqueued = await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
            enqueuedIds.Add(enqueued.ItemId);
        }

        List<WorkClaim>[] claimers = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => ClaimUntilNothingAsync(_database.CreateStore(), queue, cancellationToken)));

        IEnumerable<long> claimedIds = claimers.SelectMany(claims => claims).Select(claim => claim.Item.Id);
        Assert.Equal(enqueuedIds.Order(), claimedIds.Order());
    }

    [Fact]
    public async Task A_claim_of_two_of_three_claimable_items_returns_two_and_reports_more_claimable()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int invoice = 1; invoice <= 3; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        WorkClaimResult claimed = await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken);

        Assert.Equal(2, claimed.Claims.Count);
        Assert.True(claimed.MoreClaimable);
    }

    // The bound that the provider contract states: a claim is asked for at most 1,000 items, and a heartbeat gets at
    // most 1,000 claims, as many as a worker has lanes. The queue has one item more, so the claim reports more claimable.
    [Fact]
    public async Task A_claim_of_1000_items_and_a_heartbeat_of_their_1000_claims_succeed()
    {
        const int batch = 1000;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            for (int invoice = 1; invoice <= batch + 1; invoice++)
            {
                await store.EnqueueAsync(transaction, queue, $"invoice-{invoice}", null, null, null, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        WorkClaimResult claimed = await store.ClaimAsync(queue, batch, ConformanceDatabase.Lease, cancellationToken);
        Assert.Equal(batch, claimed.Claims.Count);
        Assert.True(claimed.MoreClaimable);

        WorkHeartbeatResult heartbeat = await store.HeartbeatAsync(claimed.Claims, ConformanceDatabase.Lease, cancellationToken);
        Assert.Equal(batch, heartbeat.Renewed.Count);
        Assert.Empty(heartbeat.Refused);
    }

    [Fact]
    public async Task A_claim_that_takes_the_last_claimable_item_reports_no_more_claimable()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int invoice = 1; invoice <= 3; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        Assert.Equal(2, (await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken)).Claims.Count);
        WorkClaimResult last = await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken);

        Assert.Single(last.Claims);
        Assert.False(last.MoreClaimable);
    }

    [Fact]
    public async Task A_claim_that_leaves_only_an_item_due_later_reports_no_more_claimable()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, TimeSpan.FromSeconds(30), cancellationToken);

        WorkClaimResult claimed = await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken);

        Assert.Equal("invoice-1", Assert.Single(claimed.Claims).Item.Key);
        Assert.False(claimed.MoreClaimable);
    }

    // The open transaction enqueues the key of the second item, as a caller's request does, and keeps its row locked.
    [Fact]
    public async Task A_claim_that_leaves_only_an_item_that_an_open_transaction_locks_reports_no_more_claimable()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, cancellationToken);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "invoice-2", null, null, null, cancellationToken);

            WorkClaimResult claimed = await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken);

            Assert.Equal("invoice-1", Assert.Single(claimed.Claims).Item.Key);
            Assert.False(claimed.MoreClaimable);
            await transaction.RollbackAsync(cancellationToken);
        }

        // Once the transaction ended, the item it locked is claimable.
        WorkClaim later = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-2", later.Item.Key);
    }

    // The claim says the time from its own now, by the database's clock, and counts no item that was due then: neither
    // the one it took nor one beyond its count, which MoreClaimable says, nor the end of a lease. The later item is
    // enqueued first, so that the earliest due time, not the first row, is said. The claims hold their items for an
    // hour, so that no move of the clock makes them claimable again.
    [Fact]
    public async Task A_claim_says_how_long_until_the_earliest_waiting_item_that_was_not_due_falls_due()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        TimeSpan lease = TimeSpan.FromHours(1);

        WorkClaimResult empty = await store.ClaimAsync(queue, 5, lease, cancellationToken);
        Assert.Empty(empty.Claims);
        Assert.Null(empty.UntilDue);

        await _database.EnqueueCommittedAsync(store, queue, "invoice-a", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-b", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-d", null, TimeSpan.FromSeconds(60), cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-c", null, TimeSpan.FromSeconds(30), cancellationToken);

        WorkClaimResult first = await store.ClaimAsync(queue, 1, lease, cancellationToken);
        Assert.Equal("invoice-a", Assert.Single(first.Claims).Item.Key);
        Assert.True(first.MoreClaimable);
        Assert.InRange(first.UntilDue!.Value, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));

        WorkClaimResult second = await store.ClaimAsync(queue, 5, lease, cancellationToken);
        Assert.Equal("invoice-b", Assert.Single(second.Claims).Item.Key);
        Assert.InRange(second.UntilDue!.Value, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(30), cancellationToken);
        WorkClaimResult third = await store.ClaimAsync(queue, 5, lease, cancellationToken);
        Assert.Equal("invoice-c", Assert.Single(third.Claims).Item.Key);
        Assert.InRange(third.UntilDue!.Value, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(30), cancellationToken);
        WorkClaimResult fourth = await store.ClaimAsync(queue, 5, lease, cancellationToken);
        Assert.Equal("invoice-d", Assert.Single(fourth.Claims).Item.Key);
        Assert.Null(fourth.UntilDue);

        // Nothing waits, and the four items are held by claims whose leases run.
        WorkClaimResult held = await store.ClaimAsync(queue, 5, lease, cancellationToken);
        Assert.Empty(held.Claims);
        Assert.Null(held.UntilDue);
    }

    // Each open transaction enqueues the key of an item, as a caller's request does, and keeps its row locked; the
    // second enqueue's delay is longer than the item's, so the item stays due at its committed time. The due item that
    // a transaction locks is not counted, because that transaction's end wakes a worker; the later one is, from its
    // committed due time. The claim returns while both transactions are open.
    [Fact]
    public async Task A_claim_counts_no_due_item_that_an_open_transaction_locks_and_waits_for_no_lock()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-a", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-b", null, TimeSpan.FromSeconds(30), cancellationToken);

        await using DbConnection lockingA = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transactionA = await lockingA.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(transactionA, queue, "invoice-a", null, null, null, cancellationToken);
        await using DbConnection lockingB = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transactionB = await lockingB.BeginTransactionAsync(cancellationToken);
        await store.EnqueueAsync(transactionB, queue, "invoice-b", null, null, TimeSpan.FromSeconds(60), cancellationToken);

        WorkClaimResult claimed = await store.ClaimAsync(queue, 5, ConformanceDatabase.Lease, cancellationToken);

        Assert.Empty(claimed.Claims);
        Assert.False(claimed.MoreClaimable);
        Assert.InRange(claimed.UntilDue!.Value, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
        await transactionA.RollbackAsync(cancellationToken);
        await transactionB.RollbackAsync(cancellationToken);
    }

    [Fact]
    public async Task An_enqueue_while_the_item_waits_makes_it_due_at_the_earlier_time()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, TimeSpan.FromSeconds(30), cancellationToken);
        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        WorkEnqueueResult second = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, second.Status);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(first.ItemId, claim.Item.Id);
    }

    // However many enqueues come while the item is held, it runs once more, as a new count of attempts.
    [Fact]
    public async Task An_enqueue_while_the_item_is_held_makes_it_run_once_more_after_its_completion()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, (await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken)).Status);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, (await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken)).Status);
        Assert.True(await store.CompleteAsync(null, first, cancellationToken));

        WorkClaim again = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(first.Item.Id, again.Item.Id);
        Assert.Equal(1, again.Item.Attempt);
        Assert.True(again.Fence > first.Fence);

        // Once more, not once per enqueue: after the second completion the item is deleted, and the key adds a new one.
        Assert.True(await store.CompleteAsync(null, again, cancellationToken));
        WorkEnqueueResult next = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, next.Status);
        Assert.NotEqual(first.Item.Id, next.ItemId);
    }

    [Fact]
    public async Task A_heartbeat_moves_the_lease()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        // The lease of 30 seconds has 10 left when the heartbeat renews it for 30 more.
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(20), cancellationToken);
        WorkHeartbeatResult heartbeat = await store.HeartbeatAsync([claim], ConformanceDatabase.Lease, cancellationToken);
        Assert.Same(claim, Assert.Single(heartbeat.Renewed));
        Assert.Empty(heartbeat.Refused);
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(20), cancellationToken);

        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    [Fact]
    public async Task An_item_whose_lease_ended_is_claimed_again_as_its_next_attempt_with_a_new_fence()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim first = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        WorkClaim second = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.Equal(1, first.Item.Attempt);
        Assert.Equal(2, second.Item.Attempt);
        Assert.True(second.Fence > first.Fence);
    }

    // The second item was enqueued while the first was held, so it was due before the first one's lease ended. A claim
    // of one still takes the first, so that an item whose holder died is taken by the next claim.
    [Fact]
    public async Task A_claim_takes_an_item_whose_lease_ended_before_a_waiting_item_that_was_due_earlier()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        WorkClaim held = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, cancellationToken);

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        WorkClaimResult claimed = await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken);

        WorkClaim taken = Assert.Single(claimed.Claims);
        Assert.Equal(held.Item.Id, taken.Item.Id);
        Assert.Equal(2, taken.Item.Attempt);
        Assert.True(claimed.MoreClaimable);
    }

    [Fact]
    public async Task The_heartbeat_and_the_completion_of_a_holder_whose_item_was_claimed_again_are_refused()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        (WorkClaim reclaimed, WorkClaim current) = await ClaimTwiceAsync(store, queue, cancellationToken);

        Assert.Same(reclaimed, Assert.Single((await store.HeartbeatAsync([reclaimed], ConformanceDatabase.Lease, cancellationToken)).Refused));
        Assert.False(await store.CompleteAsync(null, reclaimed, cancellationToken));

        // The refusals wrote nothing: the item is still held with the current fence.
        WorkHeartbeatResult heartbeat = await store.HeartbeatAsync([current], ConformanceDatabase.Lease, cancellationToken);
        Assert.Same(current, Assert.Single(heartbeat.Renewed));
        Assert.Empty(heartbeat.Refused);
    }

    // The completed coalescing item is deleted, so its row is gone.
    [Fact]
    public async Task A_heartbeat_of_a_claim_whose_item_is_gone_refuses_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.CompleteAsync(null, claim, cancellationToken));

        WorkHeartbeatResult heartbeat = await store.HeartbeatAsync([claim], ConformanceDatabase.Lease, cancellationToken);

        Assert.Same(claim, Assert.Single(heartbeat.Refused));
        Assert.Empty(heartbeat.Renewed);
    }

    // The core never sends a heartbeat of no claims, but the contract does not forbid one.
    [Fact]
    public async Task A_heartbeat_of_no_claims_returns_empty_lists_at_once_and_sends_no_statement()
    {
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);

        WorkHeartbeatResult heartbeat = await store.HeartbeatAsync([], ConformanceDatabase.Lease, TestContext.Current.CancellationToken);
        Task<WorkHeartbeatResult> cancelled = store.HeartbeatAsync([], ConformanceDatabase.Lease, new CancellationToken(canceled: true));

        Assert.Empty(heartbeat.Renewed);
        Assert.Empty(heartbeat.Refused);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.True(cancelled.IsCanceled);
        Assert.Equal(0, statements.Value);
    }

    [Fact]
    public async Task Of_two_holders_of_one_item_only_the_current_one_completes_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        (WorkClaim reclaimed, WorkClaim current) = await ClaimTwiceAsync(store, queue, cancellationToken);

        Assert.False(await store.CompleteAsync(null, reclaimed, cancellationToken));
        Assert.True(await store.CompleteAsync(null, current, cancellationToken));

        // The completed coalescing item is deleted, not merely held.
        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Empty((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
    }

    // The enqueue of the key, in a transaction still open, marks the held item to run again and locks its row. The case
    // commits once the completion waits for that lock.
    [Fact]
    public async Task A_completion_while_an_enqueue_of_the_key_is_uncommitted_waits_and_then_makes_the_item_waiting_again_if_it_committed()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Task<bool> completion;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, null, cancellationToken);

            completion = store.CompleteAsync(null, claim, cancellationToken);
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);
            Assert.False(completion.IsCompleted);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.True(await completion);
        WorkClaim again = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal(claim.Item.Id, again.Item.Id);
        Assert.Equal(1, again.Item.Attempt);
    }

    // As above, with the enqueue's transaction rolled back: it leaves no mark, so the completed item is deleted.
    [Fact]
    public async Task A_completion_while_an_enqueue_of_the_key_is_uncommitted_waits_and_then_deletes_the_item_if_it_rolled_back()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Task<bool> completion;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, null, cancellationToken);

            completion = store.CompleteAsync(null, claim, cancellationToken);
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);
            Assert.False(completion.IsCompleted);
            await transaction.RollbackAsync(cancellationToken);
        }

        Assert.True(await completion);
        WorkEnqueueResult next = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, next.Status);
        Assert.NotEqual(claim.Item.Id, next.ItemId);
    }

    // The enqueue of the key, in a transaction still open, marks the held item and locks its row, and the completion
    // waits for that lock. Its token is cancelled once it waits, and its task ends cancelled, whatever the driver reports
    // of the command it cancelled. It wrote nothing: once the enqueue rolled back, the same claim completes the item.
    [Fact]
    public async Task A_completion_that_waits_for_a_lock_ends_cancelled_when_its_token_is_cancelled_and_writes_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "invoice-7", null, null, null, cancellationToken);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            Task<bool> completion = store.CompleteAsync(null, claim, cancellation.Token);
            await _database.WaitUntilBlockedAsync(connection, cancellationToken);
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
            Assert.True(completion.IsCanceled);
            await transaction.RollbackAsync(cancellationToken);
        }

        Assert.True(await store.CompleteAsync(null, claim, cancellationToken));
    }

    // The open transaction enqueues the key of one held item, as a caller's request does, and keeps its row locked while
    // the heartbeat of both claims runs.
    [Fact]
    public async Task A_transaction_that_keeps_one_held_item_locked_delays_no_heartbeat_and_its_claim_is_neither_renewed_nor_refused()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, cancellationToken);
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken)).Claims;
        WorkClaim locked = claims.Single(claim => claim.Item.Key == "invoice-1");
        WorkClaim free = claims.Single(claim => claim.Item.Key == "invoice-2");
        WorkHeartbeatResult heartbeat;

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            await store.EnqueueAsync(transaction, queue, "invoice-1", null, null, null, cancellationToken);

            try
            {
                heartbeat = await store
                    .HeartbeatAsync([locked, free], ConformanceDatabase.Lease, cancellationToken)
                    .WaitAsync(ConformanceDatabase.Deadline, cancellationToken);
            }
            finally
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        Assert.Same(free, Assert.Single(heartbeat.Renewed));
        Assert.Empty(heartbeat.Refused);

        // Once the transaction ended, the item it locked is renewed as well.
        Assert.Same(locked, Assert.Single((await store.HeartbeatAsync([locked], ConformanceDatabase.Lease, cancellationToken)).Renewed));
    }

    // The next claimable time is a duration from the database's now, which a worker adds to the now of its own clock.
    // The later item is enqueued first, so that the earliest due time, not the first row, is returned.
    [Fact]
    public async Task The_next_claimable_time_is_the_time_until_the_earliest_waiting_item_and_zero_once_it_is_due()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        WorkNextDue empty = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Null(empty.UntilClaimable);
        Assert.Null(empty.UntilExpired);

        await _database.EnqueueCommittedAsync(store, queue, "invoice-later", null, TimeSpan.FromSeconds(60), cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-earlier", null, TimeSpan.FromSeconds(30), cancellationToken);
        WorkNextDue waiting = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.InRange(waiting.UntilClaimable!.Value, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
        Assert.Null(waiting.UntilExpired);

        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(30), cancellationToken);
        Assert.Equal(TimeSpan.Zero, (await store.GetNextDueAsync(queue, cancellationToken)).UntilClaimable);

        // Long past its due time, the item is still claimable at once, never by a negative time.
        await _database.MoveClockAsync(queue, TimeSpan.FromHours(1), cancellationToken);
        Assert.Equal(TimeSpan.Zero, (await store.GetNextDueAsync(queue, cancellationToken)).UntilClaimable);
    }

    // A worker does not wait for a lease end, which heartbeats keep moving. The held item's lease ends half a minute
    // before the waiting item is due, yet the next claimable time is the waiting item's until the lease has ended.
    [Fact]
    public async Task The_next_claimable_time_is_never_a_lease_end_and_zero_once_a_lease_ended()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilClaimable);

        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, TimeSpan.FromSeconds(60), cancellationToken);
        TimeSpan? untilClaimable = (await store.GetNextDueAsync(queue, cancellationToken)).UntilClaimable;
        Assert.InRange(untilClaimable!.Value, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(60));

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Equal(TimeSpan.Zero, (await store.GetNextDueAsync(queue, cancellationToken)).UntilClaimable);
    }

    // The depth counts the waiting items, due or not, and no held, finished or dead one; the age of the oldest due item
    // is the time since the due time of the earliest waiting item that is due, by the database's clock, and none while
    // no waiting item is due.
    [Fact]
    public async Task The_depth_counts_the_waiting_items_and_the_oldest_due_age_is_the_time_since_the_earliest_due_one_is_due()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        WorkNextDue empty = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(0, empty.Depth);
        Assert.Null(empty.OldestDueAge);

        await _database.EnqueueCommittedAsync(store, queue, "invoice-later", null, TimeSpan.FromSeconds(60), cancellationToken);
        WorkNextDue notDue = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(1, notDue.Depth);
        Assert.Null(notDue.OldestDueAge);

        await _database.EnqueueCommittedAsync(store, queue, "invoice-now", null, cancellationToken);
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(30), cancellationToken);
        WorkNextDue due = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(2, due.Depth);
        Assert.InRange(due.OldestDueAge!.Value, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(40));

        // The due item is held: the other one waits, due in half a minute.
        WorkClaim claim = Assert.Single((await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.Equal("invoice-now", claim.Item.Key);
        WorkNextDue held = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(1, held.Depth);
        Assert.Null(held.OldestDueAge);

        // It is dead, and the other one is due 10 seconds ago.
        Assert.True(await store.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken));
        await _database.MoveClockAsync(queue, TimeSpan.FromSeconds(40), cancellationToken);
        WorkNextDue dead = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(1, dead.Depth);
        Assert.InRange(dead.OldestDueAge!.Value, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20));
    }

    // The queue of runs has a waiting, a held, a finished and two dead items, and another queue a dead item of its own:
    // only the two dead items of the queue count.
    [Fact]
    public async Task The_dead_items_count_the_dead_items_of_the_queue_and_no_waiting_held_or_finished_one()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        WorkQueue otherQueue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        IWorkStore store = _database.CreateStore();
        Assert.Equal(0, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        await _database.EnqueueDeadAsync(store, otherQueue, "import-other", cancellationToken);
        string[] keys = ["import-held", "import-finished", "import-dead-1", "import-dead-2"];

        foreach (string key in keys)
        {
            await _database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        }

        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, keys.Length, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(keys.Length, claims.Count);
        WorkClaim finished = claims.Single(claim => claim.Item.Key == "import-finished");
        Assert.True(await store.CompleteAsync(null, finished, cancellationToken));

        foreach (WorkClaim dead in claims.Where(claim => claim.Item.Key is "import-dead-1" or "import-dead-2"))
        {
            Assert.True(await store.GiveUpAsync(null, dead, "The file is gone.", cancellationToken));
        }

        await _database.EnqueueCommittedAsync(store, queue, "import-waiting", null, cancellationToken);

        Assert.Equal(2, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);
    }

    // The count is exact up to 10,000 and stops at 10,001, which means more than 10,000, so that a look over a pile of
    // dead items costs no more than over 10,001.
    [Theory]
    [InlineData(10000, 10000)]
    [InlineData(10001, 10001)]
    [InlineData(10002, 10001)]
    public async Task The_dead_items_are_counted_exactly_up_to_10000_and_as_10001_above(int dead, long counted)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        await _database.InsertDeadAsync(queue, dead, cancellationToken);
        await _database.EnqueueCommittedAsync(_database.CreateStore(), queue, "import-later", null, TimeSpan.FromHours(1), cancellationToken);
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);

        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken);

        Assert.Equal(counted, next.DeadItems);
        Assert.Equal(1, next.Depth);
        Assert.Equal(1, statements.Requests);
    }

    // The contract of IWorkStore: a token that is already cancelled gives a cancelled task, and nothing is written. The
    // store's own statements are counted. The enqueue's would run in the caller's transaction, which then commits, and
    // add a waiting item, so the queue has none.
    [Fact]
    public async Task Every_operation_called_with_a_token_that_is_already_cancelled_ends_cancelled_and_sends_no_statement()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var cancelled = new CancellationToken(canceled: true);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore enqueuing = _database.CreateStore();
        await _database.EnqueueCommittedAsync(enqueuing, queue, "invoice-7", null, cancellationToken);
        WorkClaim held = Assert.Single((await enqueuing.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);
        await using DbConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        Task[] operations =
        [
            store.ApplySchemaAsync(cancelled),
            store.CheckDatabaseAsync(cancelled),
            store.EnqueueAsync(transaction, queue, "invoice-8", null, null, null, cancelled),
            store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancelled),
            store.HeartbeatAsync([held], ConformanceDatabase.Lease, cancelled),
            store.CompleteAsync(null, held, cancelled),
            store.RetryAsync(null, held, TimeSpan.FromSeconds(10), "The export was locked.", cancelled),
            store.GiveUpAsync(null, held, "The invoice is gone.", cancelled),
            store.ReleaseAsync(null, held, TimeSpan.Zero, cancelled),
            store.RequeueAsync(queue, held.Item.Id, cancelled),
            store.GetNextDueAsync(queue, cancelled),
            store.DeleteExpiredAsync(queue, 10, cancelled),
        ];

        foreach (Task operation in operations)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            Assert.True(operation.IsCanceled);
        }

        await transaction.CommitAsync(cancellationToken);
        Assert.Equal(0, statements.Value);
        Assert.Equal(0, (await enqueuing.GetNextDueAsync(queue, cancellationToken)).Depth);
    }

    // Concept section 9: a store whose statements are counted claims a batch, renews it and completes each item, as one
    // worker does, and every provider sends the same statements for it, as the rule "Statements" of docs/storage.md fixes
    // them: 1.1 per item of a batch of 10 for the claim and the completions, and one statement more for the heartbeat of
    // the batch.
    [Fact]
    public async Task A_batch_costs_one_statement_for_its_claim_one_for_its_heartbeat_and_one_for_each_completion()
    {
        const int batch = 10;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);

        IWorkStore enqueuing = _database.CreateStore();

        for (int invoice = 1; invoice <= batch; invoice++)
        {
            await _database.EnqueueCommittedAsync(enqueuing, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        var statements = new StatementCount();
        IWorkStore store = _database.CreateStore(statements);

        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, batch, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(batch, claims.Count);
        int claim = statements.Value;

        Assert.Equal(batch, (await store.HeartbeatAsync(claims, ConformanceDatabase.Lease, cancellationToken)).Renewed.Count);
        int heartbeat = statements.Value - claim;

        foreach (WorkClaim held in claims)
        {
            Assert.True(await store.CompleteAsync(null, held, cancellationToken));
        }

        int completion = statements.Value - claim - heartbeat;

        Assert.Equal(1, claim);
        Assert.Equal(1, heartbeat);
        Assert.Equal(batch, completion);
    }

    private static async Task<List<WorkClaim>> ClaimUntilNothingAsync(
        IWorkStore store,
        WorkQueue queue,
        CancellationToken cancellationToken)
    {
        var claims = new List<WorkClaim>();

        while (true)
        {
            IReadOnlyList<WorkClaim> batch = (await store.ClaimAsync(queue, 3, ConformanceDatabase.Lease, cancellationToken)).Claims;

            if (batch.Count == 0)
            {
                return claims;
            }

            claims.AddRange(batch);
        }
    }

    // One item claimed, its lease ended, and claimed again: the first claim's fence is no longer the item's.
    private async Task<(WorkClaim Reclaimed, WorkClaim Current)> ClaimTwiceAsync(
        IWorkStore store,
        WorkQueue queue,
        CancellationToken cancellationToken)
    {
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkClaim reclaimed = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        WorkClaim current = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        return (reclaimed, current);
    }
}
