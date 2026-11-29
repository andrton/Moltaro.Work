using Moltaro.Work.Samples.Worker;
using Npgsql;

namespace Moltaro.Work.Samples.Recurring;

// Work that recurs, in the frame of 03, over a coalescing queue: the handler of every run enqueues its own key with a
// delay, so that the mark to run again brings the next run. The application seeds the key at its start, with the same
// delay, which is harmless: when the item exists already, as a former run of the application left it, the enqueue
// coalesces into it. The sample ends after two runs, half a second apart.
internal static class RecurringWork
{
    // The time from one run to the next: half a second here, a day in an application.
    private static readonly TimeSpan NextRun = TimeSpan.FromMilliseconds(500);

    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);

        try
        {
            await WorkerWithoutHost.RunWorkerAsync(
                dataSource,
                Queues.DailyReports,
                client => new DailyReportHandler(client, dataSource, NextRun),
                options: null,
                RecurAsync,
                cancellationToken);
        }
        catch (NotSupportedException exception)
        {
            Console.WriteLine($"Stops here: {exception.Message}");
        }

        async Task RecurAsync(WorkClient client, WorkWorker worker, CancellationToken token)
        {
            var twoRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int runs = 0;

            // Raised on the worker's loop, one attempt after the other.
            worker.AttemptEnded += (_, ended) =>
            {
                if (ended.Outcome != WorkAttemptOutcomeEnum.Completed)
                {
                    return;
                }

                runs++;

                if (runs == 2)
                {
                    twoRuns.TrySetResult();
                }
            };

            // The seed, at the start of the application, carries the delay too. An item that a former run left waiting
            // keeps its due time, which is earlier than now plus the delay, so a restart does not bring the next run
            // forward; a new item, and so the first run, waits one interval.
            await using (NpgsqlConnection connection = await dataSource.OpenConnectionAsync(token))
            await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync(token))
            {
                WorkTransaction work = client.Join(transaction);
                WorkEnqueueResult seeded = await work.EnqueueAsync(
                    Queues.DailyReports,
                    key: "sales-report",
                    delay: NextRun,
                    cancellationToken: token);
                await transaction.CommitAsync(token);
                await work.WakeAsync(token);

                Console.WriteLine($"Seeded the sales report: {seeded.Status}, item {seeded.ItemId}.");
            }

            await twoRuns.Task.WaitAsync(token);

            Console.WriteLine("The report ran twice, each run scheduling the next.");
        }
    }
}
