using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Threading.Channels;
using Moltaro.Signals;
using Moltaro.Work.TestSupport.Conformance;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.TestSupport.Probes;

// Probes of the gauge of dead items, WorkNextDue.DeadItems and moltaro.work.dead_items, against what the changelog of
// 0.4.0, the guide's section Metrics and the documentation of WorkNextDue state, run by each provider's test project on
// its real database: the count is the queue's dead items at the look and no item in another state or of another queue; a
// requeue and a revive take an item out of it and a refused requeue does not; retention takes out each item it deletes;
// items that die and wait again while others look keep every count within the queue and leave it exact; a burst of dead
// items is counted within the bound the suite sets for a look, in the statement the look already sends; a worker reports
// the gauge at each look; and a store built as 0.3 allowed behaves as the changelog says.
public abstract class DeadItemsProbes
{
    private const string DeadItemsGauge = "moltaro.work.dead_items";

    private const string DepthGauge = "moltaro.work.depth";

    // The bound of the suite for a look over a burst, as its StaleStatisticsTests set it.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(1);

    private readonly ConformanceDatabase _database;

    protected DeadItemsProbes(ConformanceDatabase database)
    {
        _database = database;
    }

    // The provider's SQL that inserts @count dead run items of @queue, without a key, ended in the last @count
    // milliseconds.
    protected abstract string DeadBurstSql { get; }

    // Every state of every shape beside two dead items: one waiting and due, one due in an hour, one held, one whose
    // lease ended, one waiting for its retry, one deferred, one completed, and for a coalescing queue one that its
    // give-up revived because an enqueue marked it while held; another queue has three dead items of its own.
    [Theory]
    [InlineData(WorkShapeEnum.Coalescing)]
    [InlineData(WorkShapeEnum.Run)]
    [InlineData(WorkShapeEnum.Log)]
    public async Task The_count_is_the_dead_items_of_the_queue_and_no_item_in_another_state_or_of_another_queue(WorkShapeEnum shape)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(shape);
        WorkQueue other = ConformanceDatabase.CreateQueue(shape);
        IWorkStore store = _database.CreateStore();

        await _database.EnqueueCommittedAsync(store, queue, "invoice-held", null, cancellationToken);
        Assert.Single((await store.ClaimAsync(queue, 1, TimeSpan.FromHours(1), cancellationToken)).Claims);

        string[] keys = ["invoice-lease-ended", "invoice-retried", "invoice-deferred", "invoice-finished", "invoice-dead-1", "invoice-dead-2", "invoice-marked"];

        foreach (string key in keys)
        {
            await _database.EnqueueCommittedAsync(store, queue, key, null, cancellationToken);
        }

        IReadOnlyList<WorkClaim> claims = await ConformanceDatabase.ClaimBatchAsync(store, queue, keys.Length, cancellationToken);
        WorkClaim Claim(string key) => claims.Single(claim => claim.Item.Key == key);

        Assert.True(await store.RetryAsync(null, Claim("invoice-retried"), TimeSpan.FromSeconds(10), "The invoice was locked.", cancellationToken));
        Assert.True(await store.ReleaseAsync(null, Claim("invoice-deferred"), TimeSpan.FromSeconds(10), cancellationToken));
        Assert.True(await store.CompleteAsync(null, Claim("invoice-finished"), cancellationToken));
        Assert.True(await store.GiveUpAsync(null, Claim("invoice-dead-1"), "The invoice is gone.", cancellationToken));
        Assert.True(await store.GiveUpAsync(null, Claim("invoice-dead-2"), "The invoice is gone.", cancellationToken));

        if (shape == WorkShapeEnum.Coalescing)
        {
            WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-marked", null, cancellationToken);
            Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);
        }

        Assert.True(await store.GiveUpAsync(null, Claim("invoice-marked"), "The invoice is gone.", cancellationToken));
        int dead = shape == WorkShapeEnum.Coalescing ? 2 : 3;

        await _database.MoveClockAsync(queue, ConformanceDatabase.Lease + TimeSpan.FromSeconds(1), cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-due", null, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-later", null, TimeSpan.FromHours(1), cancellationToken);

        for (int index = 1; index <= 3; index++)
        {
            await _database.EnqueueDeadAsync(store, other, $"invoice-other-{index}", cancellationToken);
        }

        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken);

        Assert.Equal(dead, next.DeadItems);
        Assert.Equal(3, (await store.GetNextDueAsync(other, cancellationToken)).DeadItems);
    }

    // Three dead coalescing items: a requeue through another queue and a second requeue of a requeued item are refused
    // and leave the count, a requeue and a reviving enqueue each take one item out of it.
    [Fact]
    public async Task A_requeue_and_a_revive_take_an_item_out_of_the_count_and_a_refused_requeue_leaves_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        WorkQueue other = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult first = await _database.EnqueueDeadAsync(store, queue, "invoice-1", cancellationToken);
        await _database.EnqueueDeadAsync(store, queue, "invoice-2", cancellationToken);
        await _database.EnqueueDeadAsync(store, queue, "invoice-3", cancellationToken);
        Assert.Equal(3, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(other, first.ItemId, cancellationToken));
        Assert.Equal(3, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, first.ItemId, cancellationToken));
        Assert.Equal(2, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        Assert.Equal(WorkRequeueStatusEnum.NotDead, await store.RequeueAsync(queue, first.ItemId, cancellationToken));
        Assert.Equal(2, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        WorkEnqueueResult revived = await _database.EnqueueCommittedAsync(store, queue, "invoice-2", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, revived.Status);

        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(1, next.DeadItems);
        Assert.Equal(2, next.Depth);
    }

    // A dead run whose key a later run holds: its requeue is refused with KeyActive and it still counts; once the later
    // run completed, its requeue takes it out of the count.
    [Fact]
    public async Task A_dead_run_whose_requeue_is_refused_because_its_key_is_active_still_counts()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult dead = await _database.EnqueueDeadAsync(store, queue, "import-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "import-7", null, cancellationToken);

        Assert.Equal(WorkRequeueStatusEnum.KeyActive, await store.RequeueAsync(queue, dead.ItemId, cancellationToken));
        Assert.Equal(1, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        WorkClaim later = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
        Assert.True(await store.CompleteAsync(null, later, cancellationToken));
        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, dead.ItemId, cancellationToken));
        Assert.Equal(0, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);
    }

    // Three dead runs and two finished ones past the dead retention of an hour, under a finished retention of two hours,
    // and one dead run that died after the move: a delete of two takes two dead runs out of the count, and the next
    // delete the third; the run that died later still counts, and no finished run is deleted.
    [Fact]
    public async Task Retention_takes_each_dead_item_it_deletes_out_of_the_count_and_no_other()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(
            WorkShapeEnum.Run,
            new WorkQueueOptions { DeadRetention = TimeSpan.FromHours(1), FinishedRetention = TimeSpan.FromHours(2) });
        IWorkStore store = _database.CreateStore();

        for (int index = 1; index <= 3; index++)
        {
            await _database.EnqueueDeadAsync(store, queue, $"import-dead-{index}", cancellationToken);
        }

        for (int index = 1; index <= 2; index++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"import-finished-{index}", null, cancellationToken);
            WorkClaim finished = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);
            Assert.True(await store.CompleteAsync(null, finished, cancellationToken));
        }

        await _database.MoveClockAsync(queue, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1), cancellationToken);
        await _database.EnqueueDeadAsync(store, queue, "import-dead-later", cancellationToken);
        Assert.Equal(4, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        Assert.Equal(2, await store.DeleteExpiredAsync(queue, 2, cancellationToken));
        Assert.Equal(2, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        Assert.Equal(1, await store.DeleteExpiredAsync(queue, 10, cancellationToken));
        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(1, next.DeadItems);
        Assert.NotNull(next.UntilExpired);
    }

    // Twenty coalescing items: one store claims five at a time and gives each up, another makes each dead item wait
    // again, by a requeue and by a reviving enqueue in turn, and two others look meanwhile. Every item is waiting, held
    // or dead in every snapshot, so no look counts fewer than none or more dead and waiting items than the queue has;
    // once the churn has ended, the look counts none, and after a give-up of all twenty it counts twenty.
    [Fact]
    public async Task Items_that_die_and_wait_again_while_others_look_keep_every_count_within_the_queue_and_leave_it_exact()
    {
        const int items = 20;
        const int rounds = 50;
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int index = 0; index < items; index++)
        {
            await _database.EnqueueCommittedAsync(store, queue, $"invoice-{index}", null, cancellationToken);
        }

        Channel<WorkItem> died = Channel.CreateUnbounded<WorkItem>();
        int deaths = 0;

        Task dying = Task.Run(
            async () =>
            {
                IWorkStore dier = _database.CreateStore();

                try
                {
                    for (int round = 0; round < rounds; round++)
                    {
                        foreach (WorkClaim claim in (await dier.ClaimAsync(queue, 5, ConformanceDatabase.Lease, cancellationToken)).Claims)
                        {
                            Assert.True(await dier.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken));
                            Interlocked.Increment(ref deaths);
                            died.Writer.TryWrite(claim.Item);
                        }
                    }
                }
                finally
                {
                    died.Writer.Complete();
                }
            },
            cancellationToken);

        Task waitingAgain = Task.Run(
            async () =>
            {
                IWorkStore requeuer = _database.CreateStore();
                bool revive = false;

                await foreach (WorkItem item in died.Reader.ReadAllAsync(cancellationToken))
                {
                    if (revive)
                    {
                        WorkEnqueueResult revived = await _database.EnqueueCommittedAsync(requeuer, queue, item.Key!, null, cancellationToken);
                        Assert.Equal(WorkEnqueueStatusEnum.Added, revived.Status);
                    }
                    else
                    {
                        Assert.Equal(WorkRequeueStatusEnum.Requeued, await requeuer.RequeueAsync(queue, item.Id, cancellationToken));
                    }

                    revive = !revive;
                }
            },
            cancellationToken);

        var looks = new ConcurrentQueue<WorkNextDue>();

        Task Look()
        {
            return Task.Run(
                async () =>
                {
                    IWorkStore looker = _database.CreateStore();

                    while (!waitingAgain.IsCompleted)
                    {
                        looks.Enqueue(await looker.GetNextDueAsync(queue, cancellationToken));
                    }
                },
                cancellationToken);
        }

        await Task.WhenAll(dying, waitingAgain, Look(), Look());

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{deaths} deaths, {looks.Count} looks, at most {looks.Max(look => look.DeadItems)} dead items in one look.");
        Assert.True(looks.Max(look => look.DeadItems) > 0, "No look saw a dead item, so the probe did not run concurrently.");

        foreach (WorkNextDue look in looks)
        {
            Assert.InRange(look.DeadItems, 0, items);
            Assert.True(
                look.DeadItems + look.Depth <= items,
                $"A look counted {look.DeadItems} dead and {look.Depth} waiting items of a queue of {items}.");
        }

        WorkNextDue settled = await store.GetNextDueAsync(queue, cancellationToken);
        Assert.Equal(0, settled.DeadItems);
        Assert.Equal(items, settled.Depth);

        foreach (WorkClaim claim in await ConformanceDatabase.ClaimBatchAsync(store, queue, items, cancellationToken))
        {
            Assert.True(await store.GiveUpAsync(null, claim, "The invoice is gone.", cancellationToken));
        }

        Assert.Equal(items, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);
    }

    // 100,000 dead runs of the queue and as many of another queue, in a database of its own: the look counts the queue's
    // within the bound of the suite for a look over a burst, in the one statement that a look of an empty queue sends; one
    // more death adds one, a requeue takes one out, and a delete of 1,000 expired items takes 1,000 out.
    [Fact]
    public async Task A_look_over_100000_dead_items_counts_each_within_the_bound_of_a_look_in_the_statement_it_already_sends()
    {
        const int burst = 100000;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        WorkQueue other = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        WorkQueue empty = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        await database.EnqueueCommittedAsync(store, queue, "import-later", null, TimeSpan.FromHours(1), cancellationToken);
        await InsertDeadAsync(database, queue, burst, cancellationToken);
        await InsertDeadAsync(database, other, burst, cancellationToken);
        var statements = new StatementCount();
        IWorkStore counted = database.CreateStore(statements);
        await counted.GetNextDueAsync(empty, cancellationToken);
        int before = statements.Value;
        await counted.GetNextDueAsync(empty, cancellationToken);
        int perLook = statements.Value - before;
        before = statements.Value;

        var watch = Stopwatch.StartNew();
        WorkNextDue next = await counted.GetNextDueAsync(queue, cancellationToken).WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The look took {watch.Elapsed.TotalMilliseconds} ms.");

        Assert.Equal(burst, next.DeadItems);
        Assert.Equal(1, next.Depth);
        Assert.Equal(perLook, statements.Value - before);

        watch.Restart();
        Assert.Equal(burst, (await counted.GetNextDueAsync(queue, cancellationToken).WaitAsync(Bound, cancellationToken)).DeadItems);
        TestContext.Current.TestOutputHelper?.WriteLine($"The second look took {watch.Elapsed.TotalMilliseconds} ms.");

        WorkEnqueueResult dead = await database.EnqueueDeadAsync(store, queue, "import-dead", cancellationToken);
        Assert.Equal(burst + 1, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        Assert.Equal(WorkRequeueStatusEnum.Requeued, await store.RequeueAsync(queue, dead.ItemId, cancellationToken));
        Assert.Equal(burst, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        await database.MoveClockAsync(queue, queue.DeadRetention + TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Equal(1000, await store.DeleteExpiredAsync(queue, 1000, cancellationToken));
        Assert.Equal(burst - 1000, (await store.GetNextDueAsync(queue, cancellationToken)).DeadItems);
        Assert.Equal(burst, (await store.GetNextDueAsync(other, cancellationToken)).DeadItems);
    }

    // A caller's transaction revives a dead coalescing item, and the transaction of a give-up writes another item dead,
    // each left open while another store looks: the look waits for neither, counts the committed states, and counts
    // the change once its transaction committed.
    [Fact]
    public async Task A_look_neither_waits_for_nor_counts_ahead_of_an_uncommitted_revive_or_give_up()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        IWorkStore looker = _database.CreateStore();
        await _database.EnqueueDeadAsync(store, queue, "invoice-dead", cancellationToken);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction reviving = await connection.BeginTransactionAsync(cancellationToken);
            WorkEnqueueResult revived = await store.EnqueueAsync(reviving, queue, "invoice-dead", null, null, null, cancellationToken);
            Assert.Equal(WorkEnqueueStatusEnum.Added, revived.Status);

            Assert.Equal(1, (await looker.GetNextDueAsync(queue, cancellationToken).WaitAsync(cancellationToken)).DeadItems);

            await reviving.CommitAsync(cancellationToken);
        }

        Assert.Equal(0, (await looker.GetNextDueAsync(queue, cancellationToken)).DeadItems);

        WorkClaim held = Assert.Single((await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, cancellationToken)).Claims);

        await using (DbTransaction givingUp = await store.BeginTransactionAsync(cancellationToken))
        {
            Assert.True(await store.GiveUpAsync(givingUp, held, "The invoice is gone.", cancellationToken));

            Assert.Equal(0, (await looker.GetNextDueAsync(queue, cancellationToken).WaitAsync(cancellationToken)).DeadItems);

            await givingUp.CommitAsync(cancellationToken);
        }

        Assert.Equal(1, (await looker.GetNextDueAsync(queue, cancellationToken)).DeadItems);
    }

    // Three dead runs of the queue beside 1,000,000 dead runs of another queue, in a database of its own: the look counts
    // the queue's three within the bound of the suite for a look, because its cost grows with the queue's own dead items.
    [Fact]
    public async Task A_look_at_a_queue_with_three_dead_items_beside_a_million_of_another_queue_counts_three_within_the_bound()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase database = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);
        WorkQueue other = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run);

        for (int index = 1; index <= 3; index++)
        {
            await database.EnqueueDeadAsync(store, queue, $"import-{index}", cancellationToken);
        }

        var watch = Stopwatch.StartNew();
        await store.GetNextDueAsync(queue, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The look before the burst took {watch.Elapsed.TotalMilliseconds} ms.");

        await InsertDeadAsync(database, other, 1000000, cancellationToken);

        watch.Restart();
        WorkNextDue next = await store.GetNextDueAsync(queue, cancellationToken).WaitAsync(Bound, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"The look after the burst took {watch.Elapsed.TotalMilliseconds} ms.");

        Assert.Equal(3, next.DeadItems);

        watch.Restart();
        Assert.Equal(3, (await store.GetNextDueAsync(queue, cancellationToken).WaitAsync(Bound, cancellationToken)).DeadItems);
        TestContext.Current.TestOutputHelper?.WriteLine($"The second look after the burst took {watch.Elapsed.TotalMilliseconds} ms.");
    }

    // Three items died, and were reported, before the worker started, and nothing waits: its first look and its look at
    // the idle bound report them, and the second the item that died in another store meanwhile. The gauge is measured
    // with the depth, once per look.
    [Fact]
    public async Task A_worker_of_a_queue_with_nothing_due_reports_the_dead_items_at_its_first_look_and_at_each_idle_bound()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();

        for (int index = 1; index <= 3; index++)
        {
            await _database.EnqueueDeadAsync(store, queue, $"invoice-{index}", cancellationToken);
        }

        await _database.CompleteReportsAsync(queue, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions();
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        Assert.Equal(1, measurements.Count(DeadItemsGauge));
        Assert.Equal(3, measurements.Last(DeadItemsGauge));
        Assert.Equal(1, measurements.Count(DepthGauge));

        await _database.EnqueueDeadAsync(_database.CreateStore(), queue, "invoice-4", cancellationToken);
        await _database.CompleteReportsAsync(queue, cancellationToken);
        clock.Advance(options.IdleBound);

        await clock.WaitForTimersAsync(1, start + (options.IdleBound * 2), cancellationToken);
        Assert.Equal(2, measurements.Count(DeadItemsGauge));
        Assert.Equal(4, measurements.Last(DeadItemsGauge));
        Assert.Equal(2, measurements.Count(DepthGauge));
    }

    // Two items died before the worker started. The completion of the first attempt applies the mark of an enqueue
    // while it ran, so the look after the attempt's end returns zero and the claim follows at once: that look reports
    // the dead items before the second attempt starts.
    [Fact]
    public async Task A_look_that_finds_an_item_claimable_at_once_reports_the_dead_items_before_the_claim_that_follows_it()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueDeadAsync(store, queue, "invoice-dead-1", cancellationToken);
        await _database.EnqueueDeadAsync(store, queue, "invoice-dead-2", cancellationToken);
        await _database.CompleteReportsAsync(queue, cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var firstRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<WorkHandlerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, _) =>
        {
            if (firstRuns.TrySetResult())
            {
                return release.Task;
            }

            secondRuns.TrySetResult();

            return releaseSecond.Task;
        });
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, handler);

        try
        {
            await firstRuns.Task.WaitAsync(cancellationToken);
            int before = measurements.Count(DeadItemsGauge);

            WorkEnqueueResult marked = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
            Assert.Equal(WorkEnqueueStatusEnum.Coalesced, marked.Status);
            release.SetResult(WorkHandlerResult.Completed);

            await secondRuns.Task.WaitAsync(cancellationToken);
            Assert.True(measurements.Count(DeadItemsGauge) > before, "No look reported the dead items between the attempts.");
            Assert.Equal(2, measurements.Last(DeadItemsGauge));
            Assert.Equal(measurements.Count(DepthGauge), measurements.Count(DeadItemsGauge));
        }
        finally
        {
            release.TrySetResult(WorkHandlerResult.Completed);
            releaseSecond.TrySetResult(WorkHandlerResult.Completed);
        }
    }

    // The worker's own handler gives its item up: the look after the attempt's end reports it, and the worker then waits
    // for its idle bound.
    [Fact]
    public async Task The_look_after_a_give_up_of_the_workers_own_handler_reports_the_item_dead()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.GiveUp("The invoice is gone.")));
        var options = new WorkWorkerOptions();
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        Assert.Equal(WorkAttemptOutcomeEnum.Dead, (await worker.NextAttemptEndedAsync(cancellationToken)).Outcome);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        await worker.StopAsync();

        Assert.Equal(1, measurements.Last(DeadItemsGauge));
        Assert.Equal(measurements.Count(DepthGauge), measurements.Count(DeadItemsGauge));
    }

    // Two items died before the worker started, and their reports are pending: the worker takes them, and every look of
    // its run reports both items, which a report leaves dead.
    [Fact]
    public async Task A_worker_started_after_items_died_with_their_reports_pending_reports_them_at_each_look()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueDeadAsync(store, queue, "invoice-1", cancellationToken);
        await _database.EnqueueDeadAsync(store, queue, "invoice-2", cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        int reported = 0;
        var bothReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateReportHandler(
            (_, _) => Task.FromResult(WorkHandlerResult.Completed),
            (_, _, _) =>
            {
                if (Interlocked.Increment(ref reported) == 2)
                {
                    bothReported.TrySetResult();
                }

                return Task.CompletedTask;
            });
        var options = new WorkWorkerOptions();
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        await bothReported.Task.WaitAsync(cancellationToken);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        await worker.StopAsync();

        int looks = measurements.Count(DeadItemsGauge);
        Assert.True(looks > 0, "The worker reported no look.");
        Assert.Equal(measurements.Count(DepthGauge), looks);
        Assert.Equal(2 * looks, measurements.Sum(DeadItemsGauge));
    }

    // 2,500 dead runs expire under a dead retention of 30 seconds; with batches of 1,000 the worker's delete pass looks
    // after each batch, and the gauge goes down with each to none.
    [Fact]
    public async Task A_delete_pass_of_many_dead_items_reports_fewer_at_each_look_down_to_none()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        TimeSpan retention = TimeSpan.FromSeconds(30);
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Run, new WorkQueueOptions { DeadRetention = retention });
        IWorkStore store = _database.CreateStore();
        await InsertDeadAsync(_database, queue, 2500, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions { RetentionBatchSize = 1000 };
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        await clock.WaitForTimerAsync(start + retention, cancellationToken);
        Assert.Equal(1, measurements.Count(DeadItemsGauge));
        Assert.Equal(2500, measurements.Last(DeadItemsGauge));

        await _database.MoveClockAsync(queue, retention, cancellationToken);
        clock.Advance(retention);

        await clock.WaitForTimersAsync(1, start + retention + options.IdleBound, cancellationToken);
        await worker.StopAsync();

        Assert.Equal(0, measurements.Last(DeadItemsGauge));
        Assert.Equal(4, measurements.Count(DeadItemsGauge));
        Assert.Equal(2500 + 1500 + 500 + 0, measurements.Sum(DeadItemsGauge));
        Assert.Equal(measurements.Count(DepthGauge), measurements.Count(DeadItemsGauge));
    }

    // A store written against 0.3 that builds WorkNextDue with an object initializer, as UnfilledDeadItemsWorkStore does,
    // compiles against 0.4 unchanged, although the changelog says such a class no longer compiles until it passes
    // DeadItems. Its worker reports the gauge from the default it leaves, for a queue that keeps one dead item.
    [Fact]
    public async Task A_store_that_builds_WorkNextDue_as_0_3_allowed_does_not_report_a_queue_with_a_dead_item_as_having_none()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline();
        CancellationToken cancellationToken = deadline.Token;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await _database.EnqueueDeadAsync(store, queue, "invoice-7", cancellationToken);
        await _database.CompleteReportsAsync(queue, cancellationToken);
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var client = new WorkClient(new UnfilledDeadItemsWorkStore(store), signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions();
        using var measurements = new WorkMeasurements(queue);

        await using var worker = ConformanceWorker.Start(client, queue, handler, options);

        await clock.WaitForTimersAsync(1, start + options.IdleBound, cancellationToken);
        Assert.Equal(1, measurements.Count(DeadItemsGauge));
        Assert.Equal(1, measurements.Last(DeadItemsGauge));
    }

    // Inserts count dead runs of the queue with the provider's SQL, which is faster than as many give-ups and leaves the
    // same rows.
    private async Task InsertDeadAsync(ConformanceDatabase database, WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.OpenConnectionAsync(cancellationToken);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = DeadBurstSql;
        command.CommandTimeout = 300;

        DbParameter queueName = command.CreateParameter();
        queueName.ParameterName = "@queue";
        queueName.DbType = DbType.AnsiString;
        queueName.Value = queue.Name;
        command.Parameters.Add(queueName);

        DbParameter rows = command.CreateParameter();
        rows.ParameterName = "@count";
        rows.DbType = DbType.Int32;
        rows.Value = count;
        command.Parameters.Add(rows);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
