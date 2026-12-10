using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Moltaro.Signals;
using Moltaro.Work.Measurements.Counting;
using Moltaro.Work.Measurements.Databases;

namespace Moltaro.Work.Measurements;

// What a batch handler saves on one provider: for each BatchSize of BatchSizes, a backlog of Items items of a coalescing
// queue drained by one worker of Lanes lanes whose batch handler completes every item at once. One row is one drain. It
// counts on the client, per item, as HandlerTransactionMeasurement counts: the commands, as the conformance suite counts
// them; the commits, by a store that counts them per operation; and the round trips, which follow from the counts by
// the driver's rule, as there. Then the items per second. A batch costs one claim and one outcome command, each in a
// transaction of the store's own, so the counts per item fall as BatchSize grows.
internal static class BatchHandlerMeasurement
{
    private const int Items = 10_000;

    // Lanes × BatchSize is at most 1,000, so the largest BatchSize fits 20 lanes.
    private const int Lanes = 20;

    private static readonly int[] BatchSizes = [1, 10, 50];

    // The requests of one batch enqueue of the backlog, the most that one call takes.
    private const int RequestsPerEnqueue = 1000;

    // The longest that a drain may take before the measurement ends with a TimeoutException instead of holding the run.
    private static readonly TimeSpan Bound = TimeSpan.FromHours(1);

    public static async Task RunAsync(MeasuredDatabase database, ISignals signals, CancellationToken cancellationToken)
    {
        foreach (int batchSize in BatchSizes)
        {
            string drained = await DrainAsync(database, signals, batchSize, cancellationToken);
            ProviderMeasurement.Write(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"A batch handler of BatchSize {batchSize}, {Items:N0} items of a coalescing queue completed at once, one worker of {Lanes} lanes"),
                drained);
        }
    }

    // Enqueues the backlog and drains it with a worker whose store and data source count, from the worker's start until
    // it has stopped, so that the counts hold everything it sent. Returns the counts per item and the items per second.
    private static async Task<string> DrainAsync(MeasuredDatabase database, ISignals signals, int batchSize, CancellationToken cancellationToken)
    {
        var queue = new WorkQueue($"measurements-batch-{batchSize}-{Guid.NewGuid():N}", WorkShapeEnum.Coalescing);

        var connections = new Counter();
        var commands = new Counter();
        var begins = new Counter();
        var commits = new Counter();

        await using var dataSource = new CountingDataSource(database.DataSource, connections);
        var client = new WorkClient(new CountingWorkStore(database.CreateStore(dataSource), begins, commits), signals);

        await EnqueueAsync(database, client, queue, cancellationToken);

        TimeSpan elapsed;

        using (database.CountCommands(commands))
        {
            long startedAt = Stopwatch.GetTimestamp();
            await using RunningWorker worker = RunningWorker.Start(
                client,
                queue,
                new CompletingBatchHandler(),
                new WorkWorkerOptions { Lanes = Lanes, BatchSize = batchSize });
            await worker.WaitForCompletedAsync(Items, cancellationToken).WaitAsync(Bound, cancellationToken);
            elapsed = Stopwatch.GetElapsedTime(startedAt);
        }

        long roundTrips = commands.Value
            + commits.Value
            + (database.SendsBeginAlone ? begins.Value : 0)
            + (database.ResetsWhenOpened ? connections.Value : 0);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"per item {PerItem(commands.Value)} statements, {PerItem(commits.Value)} commits, {PerItem(roundTrips)} round trips; {Items / elapsed.TotalSeconds:N0} items per second");
    }

    // One transaction enqueues the backlog in batch enqueues of RequestsPerEnqueue and commits, through the provider's
    // data source, which counts nothing, and before the worker starts, so that its first look finds them all.
    private static async Task EnqueueAsync(MeasuredDatabase database, WorkClient client, WorkQueue queue, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.DataSource.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = client.Join(transaction);

        for (int first = 0; first < Items; first += RequestsPerEnqueue)
        {
            var requests = new List<WorkEnqueueRequest>();

            for (int invoice = first; invoice < first + RequestsPerEnqueue; invoice++)
            {
                requests.Add(new WorkEnqueueRequest(queue, Key: $"invoice-{invoice}"));
            }

            await work.EnqueueAsync(requests, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static string PerItem(long count)
    {
        return ((double)count / Items).ToString("F3", CultureInfo.InvariantCulture);
    }
}
