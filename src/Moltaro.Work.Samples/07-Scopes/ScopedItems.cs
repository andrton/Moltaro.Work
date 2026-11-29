using Moltaro.Work.Samples.Worker;
using Npgsql;

namespace Moltaro.Work.Samples.Scopes;

// Scopes, in the frame of 03: a scoped run queue handles one import per customer at a time, on a worker with two lanes.
// The two imports of customer-1 run one after another, in no promised order: a scope serializes its items, it does not
// order them, and an import that waits for a retry lets the other one run first. The import of customer-2 runs beside
// them.
internal static class ScopedItems
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);

        var handler = new CustomerImportHandler(importCount: 3);

        try
        {
            await WorkerWithoutHost.RunWorkerAsync(
                dataSource,
                Queues.CustomerImports,
                _ => handler,
                new WorkWorkerOptions { Lanes = 2 },
                ImportAsync,
                cancellationToken);
        }
        catch (NotSupportedException exception)
        {
            Console.WriteLine($"Stops here: {exception.Message}");
        }

        async Task ImportAsync(WorkClient client, WorkWorker worker, CancellationToken token)
        {
            await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(token);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(token);

            // Two files of customer 1 and one of customer 2; the scope is the customer.
            WorkTransaction work = client.Join(transaction);
            await work.EnqueueAsync(Queues.CustomerImports, scope: "customer-1", payload: "orders-a.csv", cancellationToken: token);
            await work.EnqueueAsync(Queues.CustomerImports, scope: "customer-1", payload: "orders-b.csv", cancellationToken: token);
            await work.EnqueueAsync(Queues.CustomerImports, scope: "customer-2", payload: "orders-c.csv", cancellationToken: token);
            await transaction.CommitAsync(token);
            await work.WakeAsync(token);

            Console.WriteLine("Committed two imports of customer-1 and one of customer-2.");

            await handler.AllImported.WaitAsync(token);

            Console.WriteLine(
                "The imports of customer-1 ran one after another, in an order the scope does not promise, and the "
                + "import of customer-2 beside them.");
        }
    }
}
