using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using Moltaro.Signals;
using Moltaro.Work.PostgreSql;
using Moltaro.Work.Samples.Worker;
using Npgsql;

namespace Moltaro.Work.Samples.WakeWithoutEnqueue;

// A wake without an enqueue, in the frame of 03, whose worker waits up to an idle bound of an hour. A command-line tool,
// which the application runs and waits for, enqueues a run of admin-jobs and commits. It ends before its signal client
// could connect, so its wake reaches no worker, and the run would wait for the idle bound. Once the tool has ended, the
// application, whose signals reach the worker, wakes the queue with WorkClient.WakeAsync, and the worker starts the run
// at once.
internal static class WakingWithoutEnqueue
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);

        var handler = new AdminJobHandler();
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromHours(1) };
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using MeterListener looks = ListenForAnEmptyLook(waiting);

        await WorkerWithoutHost.RunWorkerAsync(
            dataSource,
            Queues.AdminJobs,
            _ => handler,
            options,
            CommitAndWakeAsync,
            cancellationToken);

        // While the worker runs: the tool commits a run without a wake that reaches the worker, and the application
        // wakes the queue once the tool has ended.
        async Task CommitAndWakeAsync(WorkClient client, WorkWorker worker, CancellationToken token)
        {
            await waiting.Task.WaitAsync(token);

            Console.WriteLine("The worker found nothing and waits, for an hour at most.");

            WorkEnqueueResult enqueued = await RunToolAsync(dataSource, token);

            Console.WriteLine(
                $"The tool committed run {enqueued.ItemId} of {Queues.AdminJobs.Name}, and its wake reached no worker.");

            long wokenAt = Stopwatch.GetTimestamp();
            SignalSetResult woken = await client.WakeAsync(Queues.AdminJobs, token);

            // Applied with 1 group: the set reached the signal host, and a worker of the queue listens there.
            Console.WriteLine($"The application woke {Queues.AdminJobs.Name}: {woken.Status}, {woken.Groups} group.");

            long startedAt = await handler.StartedAsync(enqueued.ItemId, token);

            Console.WriteLine($"The run started {Stopwatch.GetElapsedTime(wokenAt, startedAt).TotalMilliseconds:0} ms after the wake.");
        }
    }

    // The command-line tool, a process of its own in production, which the application starts and waits for. Here it
    // runs in the sample's process and shares the sample's data source; it has a store and a client of its own.
    private static async Task<WorkEnqueueResult> RunToolAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        // The tool's signal client has a token and a port of its own and is never started, as the client of a tool that
        // ends before it could connect: a set on a client that is not connected reaches no host, then or later.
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

    // The gate of the sample, which no application needs: an application never waits like this before it calls
    // WakeAsync. The sample lets the tool commit only once the worker found nothing and waits, to show that the wake,
    // and nothing else, starts the run. It completes waiting at a look of the worker that found no waiting item,
    // through the depth that the worker measures at each look; the worker of this sample is the only one of the process
    // that runs. The gate keeps no more than that: on a database where admin-jobs holds finished runs older than its
    // retention, the worker deletes them after that look and looks again, and a run committed meanwhile may start
    // without the wake.
    private static MeterListener ListenForAnEmptyLook(TaskCompletionSource waiting)
    {
        var looks = new MeterListener();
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

        return looks;
    }
}
