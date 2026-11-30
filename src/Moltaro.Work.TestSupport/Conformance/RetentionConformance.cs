namespace Moltaro.Work.TestSupport.Conformance;

// Retention (rule 11 of concept section 3): expired items are deleted in bounded batches, a finished run after the
// finished retention and a dead item after the dead one, and never an item that is not finished or dead; the next
// expiry says when the next one is due.
public abstract class RetentionConformance
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private readonly ConformanceDatabase _database;

    protected RetentionConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_delete_removes_expired_items_in_batches_of_at_most_its_count()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { DeadRetention = Retention });
        IWorkStore store = _database.CreateStore();

        for (int invoice = 1; invoice <= 3; invoice++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{invoice}", null, cancellationToken);
        }

        foreach (WorkClaim claim in (await store.ClaimAsync(queue, 3, ConformanceDatabase.Lease, cancellationToken)).Claims)
        {
            Assert.True(await store.GiveUpAsync(claim, "The invoice is gone.", cancellationToken));
        }

        Assert.Equal(0, await store.DeleteExpiredAsync(queue, 2, cancellationToken));

        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);

        Assert.Equal(2, await store.DeleteExpiredAsync(queue, 2, cancellationToken));
        Assert.Equal(1, await store.DeleteExpiredAsync(queue, 2, cancellationToken));
        Assert.Equal(0, await store.DeleteExpiredAsync(queue, 2, cancellationToken));
    }

    // Two finished runs and one dead run, under a finished retention shorter than the dead one: a delete that applied one
    // retention to both states, or swapped them, would count otherwise.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_finished_run_and_a_dead_item_are_each_deleted_after_the_retention_of_its_state()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var options = new WorkQueueOptions { FinishedRetention = Retention, DeadRetention = Retention * 2 };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run, options);
        IWorkStore store = _database.CreateStore();

        for (int import = 1; import <= 3; import++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"import-{import}", null, cancellationToken);
        }

        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 3, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(3, claims.Count);
        Assert.True(await store.CompleteAsync(claims[0], cancellationToken));
        Assert.True(await store.CompleteAsync(claims[1], cancellationToken));
        Assert.True(await store.GiveUpAsync(claims[2], "The file is gone.", cancellationToken));

        await _database.MoveClockAsync(queue, Retention + TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Equal(2, await store.DeleteExpiredAsync(queue, 10, cancellationToken));

        await _database.MoveClockAsync(queue, Retention, cancellationToken);
        Assert.Equal(1, await store.DeleteExpiredAsync(queue, 10, cancellationToken));
    }

    // W6: the next expiry is a duration from the database's now. The dead run ends half an hour before the finished one,
    // under a dead retention twice the finished one: the finished run expires first, an hour from now, which a next
    // expiry that applied one retention to both states, or swapped them, would put elsewhere.
    [Fact]
    public async Task The_next_expiry_is_the_end_of_the_retention_of_the_earliest_finished_run_or_dead_item_by_its_state()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var options = new WorkQueueOptions { FinishedRetention = Retention, DeadRetention = Retention * 2 };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run, options);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "import-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "import-2", null, cancellationToken);
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 2, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal(2, claims.Count);
        Assert.Null((await store.GetNextDueAsync(queue, cancellationToken)).UntilExpired);

        Assert.True(await store.GiveUpAsync(claims[0], "The file is gone.", cancellationToken));
        await _database.MoveClockAsync(queue, Retention / 2, cancellationToken);
        Assert.True(await store.CompleteAsync(claims[1], cancellationToken));

        TimeSpan? untilExpired = (await store.GetNextDueAsync(queue, cancellationToken)).UntilExpired;
        Assert.InRange(untilExpired!.Value, Retention - TimeSpan.FromMinutes(1), Retention);

        await _database.MoveClockAsync(queue, Retention, cancellationToken);
        Assert.Equal(TimeSpan.Zero, (await store.GetNextDueAsync(queue, cancellationToken)).UntilExpired);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_delete_never_removes_an_item_that_waits_or_is_held()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var options = new WorkQueueOptions { FinishedRetention = Retention, DeadRetention = Retention };
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, options);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-1", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, cancellationToken);
        Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await _database.MoveClockAsync(queue, Retention * 2, cancellationToken);

        Assert.Equal(0, await store.DeleteExpiredAsync(queue, 10, cancellationToken));

        // Both are still there: the waiting one, and the held one, whose lease has ended.
        Assert.Equal(2, (await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims.Count);
    }
}
