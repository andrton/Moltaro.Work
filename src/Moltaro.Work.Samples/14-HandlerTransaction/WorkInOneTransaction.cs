using Moltaro.Work.Samples.Worker;
using Npgsql;

namespace Moltaro.Work.Samples.HandlerTransaction;

// The handler's writes and the item's outcome in one transaction, in the frame of 03: a coalescing queue whose
// HandleInTransaction is on recomputes a customer's total of orders into the application's table. The sample saves two
// orders of a customer and enqueues the customer in one transaction. The handler's first attempt writes the total and
// throws: the worker rolls the attempt's transaction back, so the total is not there, and writes a retry in a
// transaction of the store's own. The second attempt writes the total again, and the worker commits it with the
// item's completion: the total is there, and the item is gone.
internal static class WorkInOneTransaction
{
    // The customer of the sample. The samples share one database across runs, so the sample first removes the
    // customer's orders and total of an earlier run.
    private const string Customer = "customer-3";

    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);

        await RemoveCustomerAsync(dataSource, cancellationToken);

        try
        {
            await WorkerWithoutHost.RunWorkerAsync(
                dataSource,
                Queues.CustomerTotals,
                _ => new CustomerTotalHandler(),
                options: null,
                OrderAndWaitAsync,
                cancellationToken);
        }
        catch (NotSupportedException)
        {
            // Until the handler's transaction is implemented, no worker runs a queue whose HandleInTransaction is on.
            Console.WriteLine("Stops here: the handler's transaction is not implemented yet.");
        }

        // While the worker runs: a commit sends the item of the customer's total, and the sample reads the total after
        // each attempt.
        async Task OrderAndWaitAsync(WorkClient client, WorkWorker worker, CancellationToken token)
        {
            var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource<WorkItem>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Raised on the worker's loop once the transaction of an attempt committed or was rolled back and the
            // outcome was written.
            worker.AttemptEnded += (_, ended) =>
            {
                if (ended.Outcome == WorkAttemptOutcomeEnum.Retried)
                {
                    retried.TrySetResult();
                }
                else if (ended.Outcome == WorkAttemptOutcomeEnum.Completed)
                {
                    completed.TrySetResult(ended.Item);
                }
            };

            await OrderAsync(dataSource, client, token);

            // The retry waits a second, the queue's RetryDelay, so the sample reads the total before the next attempt.
            await retried.Task.WaitAsync(token);

            Console.WriteLine($"Attempt 1 failed, and its transaction was rolled back: {await ReadTotalAsync(dataSource, token)}.");

            WorkItem item = await completed.Task.WaitAsync(token);

            Console.WriteLine(
                $"Attempt {item.Attempt} committed with the item's completion: {await ReadTotalAsync(dataSource, token)}.");

            Console.WriteLine(await ItemExistsAsync(dataSource, item.Id, token)
                ? $"Item {item.Id} is still there."
                : $"Item {item.Id} is gone, as a coalescing item is after its completion.");
        }
    }

    // The application's own write and the enqueue in one transaction: two orders of the customer, and the item that
    // recomputes the customer's total. Committed, and then the workers are woken.
    private static async Task OrderAsync(NpgsqlDataSource dataSource, WorkClient client, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var orders = new NpgsqlCommand(
            "INSERT INTO sample_order (customer, amount) VALUES (@customer, 49.90), (@customer, 25.10)",
            connection,
            transaction))
        {
            orders.Parameters.AddWithValue("customer", Customer);
            await orders.ExecuteNonQueryAsync(cancellationToken);
        }

        WorkTransaction work = client.Join(transaction);
        WorkEnqueueResult enqueued = await work.EnqueueAsync(Queues.CustomerTotals, key: Customer, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await work.WakeAsync(cancellationToken);

        Console.WriteLine($"Committed two orders of {Customer} and the item of its total: {enqueued.Status}, item {enqueued.ItemId}.");
    }

    // The customer's total as another connection sees it: only what has committed.
    private static async Task<string> ReadTotalAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand read = dataSource.CreateCommand(
            "SELECT total FROM sample_customer_total WHERE customer = @customer");
        read.Parameters.AddWithValue("customer", Customer);

        return await read.ExecuteScalarAsync(cancellationToken) is decimal total
            ? $"the total of {Customer} is {total}"
            : $"{Customer} has no total";
    }

    private static async Task<bool> ItemExistsAsync(NpgsqlDataSource dataSource, long itemId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand read = dataSource.CreateCommand("SELECT count(*) FROM moltaro_work_item WHERE id = @id");
        read.Parameters.AddWithValue("id", itemId);

        return (long)(await read.ExecuteScalarAsync(cancellationToken))! > 0;
    }

    // Removes the customer's orders and total, which an earlier run of the samples left.
    private static async Task RemoveCustomerAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand remove = dataSource.CreateCommand(
            "DELETE FROM sample_order WHERE customer = @customer; DELETE FROM sample_customer_total WHERE customer = @customer");
        remove.Parameters.AddWithValue("customer", Customer);

        await remove.ExecuteNonQueryAsync(cancellationToken);
    }
}
