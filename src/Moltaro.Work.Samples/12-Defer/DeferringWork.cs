using Moltaro.Work.Samples.Worker;
using Npgsql;

namespace Moltaro.Work.Samples.Defer;

// An item that cannot run yet, in the frame of 03: a build of an application waits while an apply of the same
// application runs. Waiting is no failure, so the handler defers the build instead of asking for a retry: the item is
// due again after the delay with its attempt given back, and no reason, backoff or attempt limit applies. The sample
// starts an apply in the application's table, commits a build, ends the apply once the build was deferred, and the
// build completes at attempt 1.
internal static class DeferringWork
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);

        try
        {
            await WorkerWithoutHost.RunWorkerAsync(
                dataSource,
                Queues.Builds,
                _ => new BuildHandler(dataSource),
                options: null,
                BuildAsync,
                cancellationToken);
        }
        catch (NotSupportedException exception)
        {
            // Until Defer is implemented, the worker cannot write the handler's defer.
            Console.WriteLine($"Stops here: {exception.Message}");
        }

        // While the worker runs: an apply of shop starts, a commit sends a build of shop, and the sample ends the apply
        // once the handler deferred the build.
        async Task BuildAsync(WorkClient client, WorkWorker worker, CancellationToken token)
        {
            var deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);
            int deferrals = 0;

            // Raised on the worker's loop, one attempt after the other.
            worker.AttemptEnded += (_, ended) =>
            {
                if (ended.Outcome == WorkAttemptOutcomeEnum.Deferred)
                {
                    deferrals++;
                    deferred.TrySetResult();
                }
                else if (ended.Outcome == WorkAttemptOutcomeEnum.Completed)
                {
                    completed.TrySetResult(ended.Item);
                }
            };

            // Until Defer is implemented, the write of the defer fails, and the worker reports it here.
            worker.Failed += (_, failed) =>
            {
                if (failed.Exception is NotSupportedException notSupported)
                {
                    deferred.TrySetException(notSupported);
                }
            };

            await SetApplyRunningAsync(dataSource, running: true, token);

            Console.WriteLine("An apply of shop runs.");

            await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(token);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(token);

            // The payload names the application to build.
            WorkTransaction work = client.Join(transaction);
            WorkEnqueueResult build = await work.EnqueueAsync(Queues.Builds, payload: "shop", cancellationToken: token);
            await transaction.CommitAsync(token);
            await work.WakeAsync(token);

            Console.WriteLine($"Committed a build of shop: {build.Status}, item {build.ItemId}.");

            await deferred.Task.WaitAsync(token);
            await SetApplyRunningAsync(dataSource, running: false, token);

            Console.WriteLine("The apply of shop ended.");

            WorkItem built = await completed.Task.WaitAsync(token);

            Console.WriteLine(
                $"The build completed at attempt {built.Attempt} after {deferrals} deferral(s): a defer gives its "
                + "attempt back.");
        }
    }

    // The application's own write: an apply of shop starts or ends.
    private static async Task SetApplyRunningAsync(
        NpgsqlDataSource dataSource,
        bool running,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand write = dataSource.CreateCommand(
            "INSERT INTO sample_apply (application, running) VALUES ('shop', @running) "
            + "ON CONFLICT (application) DO UPDATE SET running = excluded.running");
        write.Parameters.AddWithValue("running", running);

        await write.ExecuteNonQueryAsync(cancellationToken);
    }
}
