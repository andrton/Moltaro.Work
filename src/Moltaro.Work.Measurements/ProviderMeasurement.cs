using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Moltaro.Signals;
using Moltaro.Work.Measurements.Databases;

namespace Moltaro.Work.Measurements;

// The times of concept section 9 on one provider, written as one block: a head that names the machine, the server and
// the driver, then one line per figure, then the outcome of the owner's rule on the index of scoped queues, then the
// cost of the handler's transaction, which HandlerTransactionMeasurement measures, and what a batch handler saves,
// which BatchHandlerMeasurement measures. The times count no statement: the conformance suite asserts each count.
// Everything goes through the public API, as an application does it, on a database of the program's own, and a worker
// waits on an in-process SignalHost, as sample 03 does.
internal sealed class ProviderMeasurement
{
    // The items of each figure of a time: each is measured alone, against an idle worker.
    private const int Items = 20;

    // The delay of each item of the figure of a due time.
    private static readonly TimeSpan DueDelay = TimeSpan.FromSeconds(2);

    // The lease of the claim whose holder dies, and the idle bound of the worker that finds its item.
    private static readonly TimeSpan DeadLease = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan DeadIdleBound = TimeSpan.FromSeconds(10);

    // Each backlog: 100,000 items of new keys, written by 20 transactions at once, 5,000 each; the scoped one in 1,000
    // scopes of 100 items; one more in batch enqueues of 1,000 requests, the most that one call takes.
    private const int BacklogItems = 100_000;

    private const int Writers = 20;

    private const int Scopes = 1000;

    private const int RequestsPerEnqueue = 1000;

    // The looks over the unscoped backlog, after one more that is not timed.
    private const int Looks = 10;

    // The dead items of a queue whose look counts them up to the bound of the count, WorkNextDue.MaxDeadItems.
    private const int DeadItems = 20_000;

    // The looks at those dead items, and as many at an empty queue in turn with them: more than the looks over the
    // backlog, because each is short and the other work of the machine varies it.
    private const int DeadLooks = 100;

    // The claims of the owner's rule: ten claims of 20 over the scoped backlog, each batch completed before the next.
    private const int Claims = 10;

    private const int ClaimBatch = 20;

    private static readonly TimeSpan ClaimLease = TimeSpan.FromSeconds(30);

    // Each drain: one worker of 20 lanes, which takes 20,000 items of its backlog (the owner, 5 December 2026).
    private const int DrainLanes = 20;

    private const int DrainItems = 20_000;

    // The longest that one wait of the program takes, so that a measurement that goes wrong ends with a TimeoutException
    // instead of holding the run. A drain of the unscoped backlog needs the most: its worker claims for each lane that
    // an attempt freed, one transaction of the store's own per claim, so the drain takes as long as 20,000 such commits
    // of the database, which a slow disk can make an hour.
    private static readonly TimeSpan Bound = TimeSpan.FromHours(2);

    private readonly MeasuredDatabase _database;

    private readonly WorkClient _client;

    private ProviderMeasurement(MeasuredDatabase database, WorkClient client)
    {
        _database = database;
        _client = client;
    }

    public static async Task RunAsync(string provider, MeasuredDatabase database, bool singleOnly, CancellationToken cancellationToken)
    {
        IWorkStore store = database.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);

        // The signals of the process: the in-process side of a host, which needs no socket, so the host is not started.
        var signalOptions = new SignalHostOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Token = RandomNumberGenerator.GetHexString(32),
        };

        await using var signals = new SignalHost(signalOptions);
        var measurement = new ProviderMeasurement(database, new WorkClient(store, signals));

        Console.WriteLine(provider);
        Write("Processor", MachineDescription.Processor);
        Write("System", MachineDescription.System);
        Write("Runtime", MachineDescription.Runtime);
        Write("Server", await database.ReadServerAsync(cancellationToken));
        Write("Driver", database.Driver);

        if (singleOnly)
        {
            await measurement.MeasureSingleAsync(store, cancellationToken);

            return;
        }

        await measurement.MeasureAsync(cancellationToken);
        await HandlerTransactionMeasurement.RunAsync(database, signals, cancellationToken);
        await BatchHandlerMeasurement.RunAsync(database, signals, cancellationToken);
        Console.WriteLine();
    }

    private async Task MeasureAsync(CancellationToken cancellationToken)
    {
        List<TimeSpan> due = await MeasureDueTimesAsync(cancellationToken);
        Write(
            $"From a due time to the start of the handler, {Items} items due {Seconds(DueDelay)} after their enqueue",
            $"median {Milliseconds(Median(due))}, largest {Milliseconds(due.Max())} (target: one second)");

        (List<TimeSpan> woken, _) = await MeasureWakesAsync(Items, 0, cancellationToken);
        Write(
            $"From a commit and its wake to the start of the handler, {Items} commits",
            $"median {Milliseconds(Median(woken))}, largest {Milliseconds(woken.Max())} (target: one wake-up)");

        TimeSpan dead = await MeasureDeadHolderAsync(cancellationToken);
        Write(
            $"From the end of a lease of {Seconds(DeadLease)} whose holder died to the start of the handler",
            $"{Seconds(dead)} (at most the worker's idle bound, {Seconds(DeadIdleBound)})");

        var unscoped = new WorkQueue(NewQueueName("unscoped"), WorkShapeEnum.Coalescing);
        double unscopedRate = await WriteBacklogAsync(unscoped, BacklogItems, cancellationToken);
        Write($"Enqueues per second, {Count(BacklogItems)} items without a scope", Count(unscopedRate));

        // A backlog of its own queue, which no later figure reads.
        var batchEnqueued = new WorkQueue(NewQueueName("batch-enqueued"), WorkShapeEnum.Coalescing);
        double batchRate = await WriteBatchBacklogAsync(batchEnqueued, cancellationToken);
        Write(
            $"Enqueues per second, {Count(BacklogItems)} items without a scope, in batch enqueues of {Count(RequestsPerEnqueue)} requests",
            Count(batchRate));

        TimeSpan look = await MeasureLookAsync(unscoped, cancellationToken);
        Write($"A look over {Count(BacklogItems)} waiting items, the mean of {Looks}", Milliseconds(look));

        (TimeSpan deadLook, TimeSpan emptyLook) = await MeasureDeadLookAsync(cancellationToken);
        Write(
            $"A look at a queue that keeps {Count(DeadItems)} dead items and nothing waiting, the median of {DeadLooks}",
            $"{Milliseconds(deadLook)}, and at an empty queue between them {Milliseconds(emptyLook)}");

        // Both backlogs are written before either drain, so that every figure but the drains comes within minutes. Each
        // queue reads its own range of the indexes, so the other backlog changes no figure of a queue.
        var scoped = new WorkQueue(NewQueueName("scoped"), WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        double scopedRate = await WriteBacklogAsync(scoped, BacklogItems, cancellationToken);
        Write($"Enqueues per second, {Count(BacklogItems)} items in {Count(Scopes)} scopes", Count(scopedRate));

        List<TimeSpan> claims = await MeasureScopedClaimsAsync(scoped, cancellationToken);
        TimeSpan claim = Median(claims);
        Write(
            $"One scoped claim of {ClaimBatch} over that backlog, the median of {Claims}",
            $"{Milliseconds(claim)}, largest {Milliseconds(claims.Max())}");

        // The thresholds of the owner's rule of 1 December 2026 are the targets of the index of scoped queues (the
        // owner, 5 December 2026): one scoped claim of a batch within 100 ms, and the scoped drain within twice the
        // unscoped one. A claim that misses its target settles it, so the drains, which can take hours, are not run.
        if (claim > TimeSpan.FromMilliseconds(100))
        {
            Write("The drains", "not run, because the scoped claim took more than 100 ms");
            Write("The owner's rule on the index of scoped queues", "missed by the scoped claim");
            return;
        }

        Drain unscopedDrain = await DrainAsync(unscoped, DrainItems, stopAfter: null, cancellationToken);
        TimeSpan u = unscopedDrain.Elapsed;
        Write($"The drain of {Count(DrainItems)} items without a scope, one worker of {DrainLanes} lanes", Seconds(u));

        Drain scopedDrain = await DrainAsync(scoped, DrainItems, stopAfter: 2 * u, cancellationToken);
        Write(
            $"The drain of {Count(DrainItems)} scoped items, one worker of {DrainLanes} lanes",
            scopedDrain.Stopped
                ? $"stopped at {Seconds(scopedDrain.Elapsed)}, twice the drain without a scope, after {Count(scopedDrain.Drained)} items"
                : Seconds(scopedDrain.Elapsed));

        // A scoped drain that stopped took more than twice as long as the unscoped one.
        bool drainSlow = scopedDrain.Stopped || scopedDrain.Elapsed > 2 * u;
        string outcome = drainSlow
            ? "missed by the scoped drain"
            : "kept: a scoped claim within 100 ms and the scoped drain within twice the unscoped one";
        Write("The owner's rule on the index of scoped queues", outcome);
    }

    // Each item due DueDelay after its enqueue, committed and woken while the worker is idle: the time from its due time
    // to the start of its handler. Its due time is the database's now at the enqueue plus the delay; the program takes
    // the instant before it opens the connection and begins the transaction of the enqueue, so a figure is too long by
    // at most the time to open that connection, begin that transaction and send the enqueue.
    private async Task<List<TimeSpan>> MeasureDueTimesAsync(CancellationToken cancellationToken)
    {
        var queue = new WorkQueue(NewQueueName("due"), WorkShapeEnum.Coalescing);
        var handler = new StartingHandler();
        var delays = new List<TimeSpan>();

        await using RunningWorker worker = RunningWorker.Start(_client, queue, handler, options: null);
        await worker.WaitForFirstLookAsync(cancellationToken).WaitAsync(Bound, cancellationToken);

        for (int item = 1; item <= Items; item++)
        {
            long beforeOpen = Stopwatch.GetTimestamp();
            await CommitAsync(queue, $"invoice-{item}", DueDelay, wake: true, cancellationToken);
            long startedAt = await handler.NextStartAsync(cancellationToken).AsTask().WaitAsync(Bound, cancellationToken);

            delays.Add(Stopwatch.GetElapsedTime(beforeOpen, startedAt) - DueDelay);
            await worker.WaitForCompletedAsync(item, cancellationToken).WaitAsync(Bound, cancellationToken);
        }

        return delays;
    }

    // Separate the worker's end-to-end delay from the cost of each store call on an idle queue.
    private async Task MeasureSingleAsync(IWorkStore store, CancellationToken cancellationToken)
    {
        const int count = 200;
        const int warmup = 20;
        var (starts, completions) = await MeasureWakesAsync(count, warmup, cancellationToken);
        WriteDistribution("Commit to handler start", starts);
        WriteDistribution("Commit to observed completion", completions);

        var queue = new WorkQueue(NewQueueName("single"), WorkShapeEnum.Coalescing);
        var claims = new List<TimeSpan>();
        var writes = new List<TimeSpan>();

        for (int item = 1; item <= warmup + count; item++)
        {
            await CommitAsync(queue, $"invoice-{item}", delay: null, wake: false, cancellationToken);
            long start = Stopwatch.GetTimestamp();
            WorkClaimResult result = await store.ClaimAsync(queue, 1, ClaimLease, cancellationToken);
            long claimed = Stopwatch.GetTimestamp();
            var outcome = new WorkOutcome(result.Claims.Single(), WorkOutcomeKindEnum.Complete);
            WorkOutcomeResult written = await store.WriteOutcomesAsync([outcome], cancellationToken);
            long completed = Stopwatch.GetTimestamp();

            if (!written.Written.Single())
            {
                throw new InvalidOperationException("The fence refused the measured completion.");
            }

            if (item > warmup)
            {
                claims.Add(Stopwatch.GetElapsedTime(start, claimed));
                writes.Add(Stopwatch.GetElapsedTime(claimed, completed));
            }
        }

        WriteDistribution("Claim", claims);
        WriteDistribution("Completion write", writes);
    }

    private static void WriteDistribution(string operation, List<TimeSpan> times)
    {
        times.Sort();

        string Percentile(int percent)
        {
            int rank = (times.Count * percent + 99) / 100;

            return times[rank - 1].TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture);
        }

        Write($"{operation}, {times.Count} items", $"p50 {Percentile(50)}, p95 {Percentile(95)}, p99 {Percentile(99)} ms");
    }

    // Each item due at once, committed and woken while the worker is idle: the time from the return of the commit to the
    // start of its handler.
    private async Task<(List<TimeSpan> Starts, List<TimeSpan> Completions)> MeasureWakesAsync(
        int count, int warmup, CancellationToken cancellationToken)
    {
        var queue = new WorkQueue(NewQueueName("wake"), WorkShapeEnum.Coalescing);
        var handler = new StartingHandler();
        var starts = new List<TimeSpan>();
        var completions = new List<TimeSpan>();

        await using RunningWorker worker = RunningWorker.Start(_client, queue, handler, options: new WorkWorkerOptions { Lanes = 1 });
        await worker.WaitForFirstLookAsync(cancellationToken).WaitAsync(Bound, cancellationToken);

        for (int item = 1; item <= warmup + count; item++)
        {
            long committedAt = await CommitAsync(queue, $"invoice-{item}", delay: null, wake: true, cancellationToken);
            long startedAt = await handler.NextStartAsync(cancellationToken).AsTask().WaitAsync(Bound, cancellationToken);

            await worker.WaitForCompletedAsync(item, cancellationToken).WaitAsync(Bound, cancellationToken);

            if (startedAt < committedAt)
            {
                throw new InvalidOperationException("An earlier attempt started again during the measurement.");
            }

            if (item > warmup)
            {
                starts.Add(Stopwatch.GetElapsedTime(committedAt, startedAt));
                completions.Add(Stopwatch.GetElapsedTime(committedAt));
            }
        }

        return (starts, completions);
    }

    // An item committed without a wake is claimed at once by a holder that dies, with a lease of DeadLease, beside an
    // idle worker whose idle bound is DeadIdleBound. The worker does not wait for lease ends: its look at its idle bound
    // finds the ended lease, and its claim takes the item. The lease ends DeadLease after the database's now at the
    // claim, so the figure, from the instant before the claim, is at most the claim's round trip too long.
    private async Task<TimeSpan> MeasureDeadHolderAsync(CancellationToken cancellationToken)
    {
        var queue = new WorkQueue(NewQueueName("dead-holder"), WorkShapeEnum.Coalescing);
        var handler = new StartingHandler();
        var options = new WorkWorkerOptions { IdleBound = DeadIdleBound };

        await using RunningWorker worker = RunningWorker.Start(_client, queue, handler, options);
        await worker.WaitForFirstLookAsync(cancellationToken).WaitAsync(Bound, cancellationToken);

        await CommitAsync(queue, "invoice-1", delay: null, wake: false, cancellationToken);
        long claimedAt = Stopwatch.GetTimestamp();
        WorkClaimResult held = await _database.CreateStore().ClaimAsync(queue, 1, DeadLease, cancellationToken);

        if (held.Claims.Count != 1)
        {
            throw new InvalidOperationException("The holder that dies claimed no item.");
        }

        long startedAt = await handler.NextStartAsync(cancellationToken).AsTask().WaitAsync(Bound, cancellationToken);

        return Stopwatch.GetElapsedTime(claimedAt, startedAt) - DeadLease;
    }

    // Writes a backlog of items through the public API, as an application writes it: Writers transactions at once, each
    // joining the client, enqueuing its share of new keys due at once, committing and waking. Returns the enqueues per
    // second.
    private async Task<double> WriteBacklogAsync(WorkQueue queue, int items, CancellationToken cancellationToken)
    {
        long startedAt = Stopwatch.GetTimestamp();

        await Task.WhenAll(Enumerable.Range(0, Writers).Select(async writer =>
        {
            await using DbConnection connection = await _database.DataSource.OpenConnectionAsync(cancellationToken);
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            WorkTransaction work = _client.Join(transaction);

            for (int invoice = writer; invoice < items; invoice += Writers)
            {
                string? scope = queue.Scoped ? $"customer-{invoice % Scopes}" : null;
                await work.EnqueueAsync(queue, key: $"invoice-{invoice}", scope: scope, cancellationToken: cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);
        })).WaitAsync(Bound, cancellationToken);

        return items / Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
    }

    // Writes a backlog of BacklogItems as WriteBacklogAsync does, by the same Writers transactions at once, each
    // enqueuing its share in batch enqueues of RequestsPerEnqueue requests instead of one enqueue per item, the last one
    // with what is left. Returns the enqueues per second.
    private async Task<double> WriteBatchBacklogAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        long startedAt = Stopwatch.GetTimestamp();

        await Task.WhenAll(Enumerable.Range(0, Writers).Select(async writer =>
        {
            await using DbConnection connection = await _database.DataSource.OpenConnectionAsync(cancellationToken);
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            WorkTransaction work = _client.Join(transaction);
            var requests = new List<WorkEnqueueRequest>();

            for (int invoice = writer; invoice < BacklogItems; invoice += Writers)
            {
                requests.Add(new WorkEnqueueRequest(queue, Key: $"invoice-{invoice}"));

                if (requests.Count == RequestsPerEnqueue)
                {
                    await work.EnqueueAsync(requests, cancellationToken);
                    requests = [];
                }
            }

            if (requests.Count > 0)
            {
                await work.EnqueueAsync(requests, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);
        })).WaitAsync(Bound, cancellationToken);

        return BacklogItems / Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
    }

    // The mean of Looks looks at the backlog, after one that warms the connection and checks that every item waits.
    private async Task<TimeSpan> MeasureLookAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        IWorkStore store = _database.CreateStore();
        WorkNextDue first = await store.GetNextDueAsync(queue, cancellationToken);

        if (first.Depth != BacklogItems)
        {
            throw new InvalidOperationException($"The backlog has {first.Depth} waiting items, not {BacklogItems}.");
        }

        long startedAt = Stopwatch.GetTimestamp();

        for (int look = 0; look < Looks; look++)
        {
            await store.GetNextDueAsync(queue, cancellationToken);
        }

        return Stopwatch.GetElapsedTime(startedAt) / Looks;
    }

    // A queue whose items, DeadItems of them, were written as a backlog and given up through the store, Writers stores
    // at once, each claiming ClaimBatch at a time. Its looks take turns with as many at an empty queue, so that the
    // machine's other work slows both alike and the medians say what the count of the dead items adds to a look. The
    // first look at each is not timed: it warms the connection, and at the dead items it checks that their count stopped
    // at its bound.
    private async Task<(TimeSpan Dead, TimeSpan Empty)> MeasureDeadLookAsync(CancellationToken cancellationToken)
    {
        var queue = new WorkQueue(NewQueueName("dead"), WorkShapeEnum.Coalescing);
        await WriteBacklogAsync(queue, DeadItems, cancellationToken);

        await Task.WhenAll(Enumerable.Range(0, Writers).Select(async _ =>
        {
            IWorkStore giver = _database.CreateStore();

            while (true)
            {
                WorkClaimResult claimed = await giver.ClaimAsync(queue, ClaimBatch, ClaimLease, cancellationToken);

                if (claimed.Claims.Count == 0)
                {
                    return;
                }

                foreach (WorkClaim held in claimed.Claims)
                {
                    await giver.GiveUpAsync(null, held, "The invoice is gone.", cancellationToken);
                }
            }
        })).WaitAsync(Bound, cancellationToken);

        var empty = new WorkQueue(NewQueueName("empty"), WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        WorkNextDue first = await store.GetNextDueAsync(queue, cancellationToken);

        if (first.DeadItems != WorkNextDue.MaxDeadItems || first.Depth != 0)
        {
            throw new InvalidOperationException(
                $"The queue of dead items has {first.DeadItems} dead and {first.Depth} waiting items, not {WorkNextDue.MaxDeadItems} and none.");
        }

        await store.GetNextDueAsync(empty, cancellationToken);
        var deadLooks = new List<TimeSpan>();
        var emptyLooks = new List<TimeSpan>();

        for (int look = 0; look < DeadLooks; look++)
        {
            long deadAt = Stopwatch.GetTimestamp();
            await store.GetNextDueAsync(queue, cancellationToken);
            deadLooks.Add(Stopwatch.GetElapsedTime(deadAt));

            long emptyAt = Stopwatch.GetTimestamp();
            await store.GetNextDueAsync(empty, cancellationToken);
            emptyLooks.Add(Stopwatch.GetElapsedTime(emptyAt));
        }

        return (Median(deadLooks), Median(emptyLooks));
    }

    // Claims ClaimBatch items of the scoped backlog through the store, Claims times, and completes each batch before the
    // next claim: the time of each claim.
    private async Task<List<TimeSpan>> MeasureScopedClaimsAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        IWorkStore store = _database.CreateStore();
        var times = new List<TimeSpan>();

        for (int claim = 0; claim < Claims; claim++)
        {
            long startedAt = Stopwatch.GetTimestamp();
            WorkClaimResult claimed = await store.ClaimAsync(queue, ClaimBatch, ClaimLease, cancellationToken);
            times.Add(Stopwatch.GetElapsedTime(startedAt));

            if (claimed.Claims.Count != ClaimBatch)
            {
                throw new InvalidOperationException($"A scoped claim of {ClaimBatch} took {claimed.Claims.Count} items.");
            }

            foreach (WorkClaim held in claimed.Claims)
            {
                await store.CompleteAsync(null, held, cancellationToken);
            }
        }

        return times;
    }

    // One worker of DrainLanes lanes, whose handler completes at once, from its start to its last completion of the
    // queue's items. With stopAfter it stops once it has taken that long, and reports how many items it drained.
    private async Task<Drain> DrainAsync(WorkQueue queue, int items, TimeSpan? stopAfter, CancellationToken cancellationToken)
    {
        long startedAt = Stopwatch.GetTimestamp();
        await using RunningWorker worker = RunningWorker.Start(
            _client,
            queue,
            new CompletingHandler(),
            new WorkWorkerOptions { Lanes = DrainLanes });

        try
        {
            await worker.WaitForCompletedAsync(items, cancellationToken).WaitAsync(stopAfter ?? Bound, cancellationToken);

            return new Drain(Stopwatch.GetElapsedTime(startedAt), items, Stopped: false);
        }
        catch (TimeoutException) when (stopAfter is { } limit)
        {
            return new Drain(limit, worker.Completed, Stopped: true);
        }
    }

    // Enqueues the key in a transaction of its own and commits it, then wakes the workers when wake says so, as an
    // application does. Returns the timestamp at which the commit returned.
    private async Task<long> CommitAsync(WorkQueue queue, string key, TimeSpan? delay, bool wake, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await _database.DataSource.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = _client.Join(transaction);

        await work.EnqueueAsync(queue, key: key, delay: delay, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        long committedAt = Stopwatch.GetTimestamp();

        if (wake)
        {
            await work.WakeAsync(cancellationToken);
        }

        return committedAt;
    }

    private static string NewQueueName(string figure)
    {
        return $"measurements-{figure}-{Guid.NewGuid():N}";
    }

    private static TimeSpan Median(List<TimeSpan> times)
    {
        List<TimeSpan> sorted = [.. times.Order()];
        int middle = sorted.Count / 2;

        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    // Writes one line of a figure, in the block of the provider.
    public static void Write(string figure, string value)
    {
        Console.WriteLine($"  {figure}: {value}");
    }

    private static string Milliseconds(TimeSpan time)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{time.TotalMilliseconds:F1} ms");
    }

    private static string Seconds(TimeSpan time)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{time.TotalSeconds:0.##} s");
    }

    private static string Count(double count)
    {
        return count.ToString("N0", CultureInfo.InvariantCulture);
    }
}
