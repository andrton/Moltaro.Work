using System.Net;
using System.Security.Cryptography;
using Moltaro.Signals;
using Moltaro.Work.PostgreSql;
using Npgsql;

namespace Moltaro.Work.Samples.Enqueue;

// Sending work: the store applies the schema of Moltaro.Work where it is missing; then a business write and a coalescing
// enqueue in one transaction of the application, which the application commits before it wakes the workers of the
// queue. The item exists if and only if the invoice line does.
internal static class EnqueueInTransaction
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        // The application owns its data source and disposes it after the store's last use.
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);
        var store = new PostgreSqlWorkStore(dataSource);

        // The signals through which the wake after a commit reaches the workers: here the in-process side of a host,
        // which needs no socket, so the host is not started. A process that only sends work would use a SignalClient
        // of its host.
        var signalOptions = new SignalHostOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Token = RandomNumberGenerator.GetHexString(32),
        };

        await using var signals = new SignalHost(signalOptions);

        // The queue is declared once, as in 01.
        var invoiceTotals = new WorkQueue("invoice-totals", WorkShapeEnum.Coalescing);

        try
        {
            // Once at the start of the application: the tables of Moltaro.Work are created where they are missing, and
            // nothing changes where they are in place.
            await store.ApplySchemaAsync(cancellationToken);

            Console.WriteLine($"The schema of Moltaro.Work, version {PostgreSqlWorkStore.SchemaVersion}, is in place.");

            // One client over the store serves the whole application.
            var client = new WorkClient(store, signals);

            await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (var addLine = new NpgsqlCommand(
                "INSERT INTO sample_invoice_line (invoice_id, amount) VALUES (@invoice, @amount)",
                connection,
                transaction))
            {
                addLine.Parameters.AddWithValue("invoice", 42L);
                addLine.Parameters.AddWithValue("amount", 19.90m);
                await addLine.ExecuteNonQueryAsync(cancellationToken);
            }

            Console.WriteLine("Added a line to invoice 42, in a transaction not committed yet.");

            // The key names the invoice: however many lines change before a worker takes it, it is one item.
            WorkTransaction work = client.Join(transaction);
            WorkEnqueueResult enqueued = await work.EnqueueAsync(
                invoiceTotals,
                key: "invoice-42",
                cancellationToken: cancellationToken);

            Console.WriteLine($"Enqueued the totals of invoice 42 in the same transaction: {enqueued.Status}, item {enqueued.ItemId}.");

            // The application commits its own transaction; then it wakes the workers of the queues it enqueued into.
            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);

            Console.WriteLine("Committed: the line and its item exist together, and the workers of invoice-totals are woken.");
        }
        catch (NotSupportedException exception)
        {
            Console.WriteLine($"Stops here: {exception.Message}");
        }
    }
}
