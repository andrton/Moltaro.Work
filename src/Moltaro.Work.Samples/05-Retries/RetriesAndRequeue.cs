using Moltaro.Work.Samples.Worker;
using Npgsql;

namespace Moltaro.Work.Samples.Retries;

// Failures, in the frame of 03, over two coalescing queues, each watched through the AttemptEnded event of its worker:
// a handler that asks for a retry with its reason and completes at its next attempt, and that gives up an item that
// cannot succeed; and a handler that throws until its item is dead after the queue's attempt limit, kept with its
// reason, and the requeue that puts the dead item back once the cause is fixed.
internal static class RetriesAndRequeue
{
    // The worker leaves an attempt that does not complete to its lease, and reports no outcome of it, until it writes
    // retries and give-ups; the workers below would wait for outcomes that do not come, so the sample stops before them.
    public static Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        Console.WriteLine("Stops here: the worker's write of a retry and of a give-up is not implemented yet.");

        return Task.CompletedTask;
    }

    // The sample itself, which RunAsync runs once the worker writes retries and give-ups.
    private static async Task RunWorkersAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);

        var exportHandler = new InvoiceExportHandler();
        var webhookHandler = new WebhookHandler();

        try
        {
            await WorkerWithoutHost.RunWorkerAsync(
                dataSource,
                Queues.InvoiceExports,
                _ => exportHandler,
                options: null,
                ExportAsync,
                cancellationToken);

            await WorkerWithoutHost.RunWorkerAsync(
                dataSource,
                Queues.WebhookDeliveries,
                _ => webhookHandler,
                options: null,
                DeliverAsync,
                cancellationToken);
        }
        catch (NotSupportedException exception)
        {
            Console.WriteLine($"Stops here: {exception.Message}");
        }

        // Invoice 42 is exported at its second attempt; invoice 43 is given up at its first.
        async Task ExportAsync(WorkClient client, WorkWorker worker, CancellationToken token)
        {
            var exported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Raised on the worker's loop once the outcome of an attempt is written, so a subscriber does little.
            worker.AttemptEnded += (_, ended) =>
            {
                Print(ended);

                if (ended.Outcome == WorkAttemptOutcomeEnum.Completed)
                {
                    exported.TrySetResult();
                }

                if (ended.Outcome == WorkAttemptOutcomeEnum.Dead)
                {
                    givenUp.TrySetResult();
                }
            };

            await EnqueueAsync(dataSource, client, Queues.InvoiceExports, "invoice-42", token);
            await EnqueueAsync(dataSource, client, Queues.InvoiceExports, "invoice-43", token);

            await Task.WhenAll(exported.Task, givenUp.Task).WaitAsync(token);
        }

        async Task DeliverAsync(WorkClient client, WorkWorker worker, CancellationToken token)
        {
            var dead = new TaskCompletionSource<WorkAttemptEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivered = new TaskCompletionSource<WorkAttemptEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            worker.AttemptEnded += (_, ended) =>
            {
                Print(ended);

                if (ended.Outcome == WorkAttemptOutcomeEnum.Dead)
                {
                    dead.TrySetResult(ended);
                }

                if (ended.Outcome == WorkAttemptOutcomeEnum.Completed)
                {
                    delivered.TrySetResult(ended);
                }
            };

            long deliveryId = await EnqueueAsync(dataSource, client, Queues.WebhookDeliveries, "order-18", token);

            WorkAttemptEndedEventArgs given = await dead.Task.WaitAsync(token);

            Console.WriteLine($"Item {deliveryId} is dead after {given.Item.Attempt} attempts, with its reason kept.");

            // The receiver is fixed; the dead item is put back and delivered. A dead item is never claimed, so no
            // handler runs while the receiver comes up.
            webhookHandler.ReceiverIsUp = true;

            WorkRequeueStatusEnum requeued = await client.RequeueAsync(Queues.WebhookDeliveries, deliveryId, token);

            Console.WriteLine($"Requeued item {deliveryId}: {requeued}.");

            WorkAttemptEndedEventArgs done = await delivered.Task.WaitAsync(token);

            Console.WriteLine($"Item {deliveryId} was delivered at attempt {done.Item.Attempt}, counted from zero again.");
        }
    }

    // A transaction of the application that enqueues the coalescing item of one key; returns the item's id.
    private static async Task<long> EnqueueAsync(
        NpgsqlDataSource dataSource,
        WorkClient client,
        WorkQueue queue,
        string key,
        CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        WorkTransaction work = client.Join(transaction);
        WorkEnqueueResult enqueued = await work.EnqueueAsync(queue, key: key, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await work.WakeAsync(cancellationToken);

        Console.WriteLine($"Committed item {enqueued.ItemId} of {queue.Name}: {key}.");

        return enqueued.ItemId;
    }

    // One line per attempt, as AttemptEnded reports it. A reason that is the text of an exception has many lines, of
    // which the first is printed.
    private static void Print(WorkAttemptEndedEventArgs ended)
    {
        string outcome = $"Attempt {ended.Item.Attempt} of {ended.Item.Key}: {ended.Outcome}";

        if (ended.Reason is null)
        {
            Console.WriteLine($"{outcome}.");

            return;
        }

        string firstLine = ended.Reason.ReplaceLineEndings("\n").Split('\n')[0];

        Console.WriteLine($"{outcome}, \"{firstLine}\".");
    }
}
