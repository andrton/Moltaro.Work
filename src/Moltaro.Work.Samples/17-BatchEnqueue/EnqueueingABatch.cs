using System.Net;
using System.Security.Cryptography;
using Moltaro.Signals;
using Moltaro.Work.PostgreSql;
using Npgsql;

namespace Moltaro.Work.Samples.BatchEnqueue;

// Many items in one command, in the frame of 02: one change of order 17, in the application's transaction, needs the
// coalescing item of the order's summary and the log items of two notices, two queues of different shapes. One batch
// enqueue writes the three items in one command, with one result per request, in their order; after the commit each
// queue is woken once.
internal static class EnqueueingABatch
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);
        var store = new PostgreSqlWorkStore(dataSource);

        // The in-process side of a signal host, as in 02: it needs no socket, so the host is not started.
        var signalOptions = new SignalHostOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Token = RandomNumberGenerator.GetHexString(32),
        };

        await using var signals = new SignalHost(signalOptions);

        await store.ApplySchemaAsync(cancellationToken);

        var client = new WorkClient(store, signals);

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The application's own write: line 3 of order 17 now holds two pieces.
        await using (var changeLine = new NpgsqlCommand(
            "INSERT INTO sample_order_line (order_id, line, quantity) VALUES (17, 3, 2) "
            + "ON CONFLICT (order_id, line) DO UPDATE SET quantity = excluded.quantity",
            connection,
            transaction))
        {
            await changeLine.ExecuteNonQueryAsync(cancellationToken);
        }

        Console.WriteLine("Changed line 3 of order 17, in a transaction not committed yet.");

        WorkTransaction work = client.Join(transaction);
        IReadOnlyList<WorkEnqueueResult> results;

        try
        {
            // The summary of order 17 and its two notices, in one command of the same transaction.
            results = await work.EnqueueAsync(
                [
                    new WorkEnqueueRequest(Queues.OrderSummaries, Key: "order-17"),
                    new WorkEnqueueRequest(Queues.OrderNotices, Payload: """{"order":17,"to":"customer"}"""),
                    new WorkEnqueueRequest(Queues.OrderNotices, Payload: """{"order":17,"to":"warehouse"}"""),
                ],
                cancellationToken);
        }
        catch (NotSupportedException)
        {
            Console.WriteLine("Stops here: the batch enqueue is not implemented yet.");

            return;
        }

        // The application commits its own transaction; then each of the two queues is woken once.
        await transaction.CommitAsync(cancellationToken);
        await work.WakeAsync(cancellationToken);

        // One result per request, in the order of the requests. The summary is Added on the first run and Coalesced on
        // a later one, while its item still waits; each notice is a new item.
        foreach (WorkEnqueueResult result in results)
        {
            Console.WriteLine($"{result.Status}, item {result.ItemId}");
        }

        Console.WriteLine("Committed: the line and its three items exist together, and order-summaries and order-notices are woken.");
    }
}
