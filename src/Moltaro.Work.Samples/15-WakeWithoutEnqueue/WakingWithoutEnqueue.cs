using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using Moltaro.Signals;
using Moltaro.Work.PostgreSql;
using Moltaro.Work.Samples.Worker;
using Npgsql;

namespace Moltaro.Work.Samples.WakeWithoutEnqueue;

// A wake without an enqueue, in the frame of 03, whose worker waits up to an idle bound of an hour. A command-line tool
// enqueues a run of admin-jobs and commits. It ends before its signal client could connect, so its wake reaches no
// worker, and the run would wait for the idle bound. The application, whose signals reach the worker, then wakes the
// queue with WorkClient.WakeAsync, and the worker starts the run at once.
internal static class WakingWithoutEnqueue
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);

        var handler = new AdminJobHandler();
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromHours(1) };

        // The sample lets the tool commit only once the worker found nothing and waits, so that nothing but a wake
        // starts the run before the idle bound. It sees that through the depth the worker measures at each look; the
        // worker of this sample is the only one of the process that runs.
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var looks = new MeterListener();
        looks.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == WorkMetrics.MeterName && instrument.Name == "moltaro.work.depth")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        looks.SetMeasurementEventCallback<long>((_, depth, _, _) =>
        {
            if (depth == 0)
            {
                waiting.TrySetResult();
            }
        });
        looks.Start();

        await WorkerWithoutHost.RunWorkerAsync(
            dataSource,
            Queues.AdminJobs,
            _ => handler,
            options,
            CommitAndWakeAsync,
            cancellationToken);

        // While the worker runs: the tool commits a run without a wake that reaches the worker, and the application
        // wakes the queue.
        async Task CommitAndWakeAsync(WorkClient client, WorkWorker worker, CancellationToken token)
        {
            await waiting.Task.WaitAsync(token);

            Console.WriteLine("The worker found nothing and waits, for an hour at most.");

            WorkEnqueueResult enqueued = await RunToolAsync(dataSource, token);

            Console.WriteLine(
                $"The tool committed run {enqueued.ItemId} of {Queues.AdminJobs.Name}, and its wake reached no worker.");

            long wokenAt = Stopwatch.GetTimestamp();
            SignalSetResult woken;

            try
            {
                woken = await client.WakeAsync(Queues.AdminJobs, token);
            }
            catch (NotSupportedException)
            {
                Console.WriteLine("Stops here: a wake without an enqueue is not implemented yet.");

                return;
            }

            // Applied with 1 group: the set reached the signal host, and a worker of the queue listens there.
            Console.WriteLine($"The application woke {Queues.AdminJobs.Name}: {woken.Status}, {woken.Groups} group.");

            long startedAt = await handler.StartedAsync(enqueued.ItemId, token);

            Console.WriteLine($"The run started {Stopwatch.GetElapsedTime(wokenAt, startedAt).TotalMilliseconds:0} ms after the wake.");
        }
    }

    // The command-line tool, a process of its own in production, with a data source and a client of its own. Its
    // signal client is configured as every client of the deployment, but the tool ends before it could connect, so it
    // is not started here: a set on a client that is not connected reaches no host, then or later.
    private static async Task<WorkEnqueueResult> RunToolAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var signalOptions = new SignalClientOptions
        {
            HostEndPoint = new IPEndPoint(IPAddress.Loopback, 7090),
            Token = RandomNumberGenerator.GetHexString(32),
        };

        await using var signals = new SignalClient(signalOptions);
        var client = new WorkClient(new PostgreSqlWorkStore(dataSource), signals);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        WorkTransaction work = client.Join(transaction);
        WorkEnqueueResult enqueued = await work.EnqueueAsync(
            Queues.AdminJobs,
            payload: """{"job":"rebuild-search-index"}""",
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await work.WakeAsync(cancellationToken);

        return enqueued;
    }
}
