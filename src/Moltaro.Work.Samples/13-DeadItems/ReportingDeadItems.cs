using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moltaro.Signals.Hosting;
using Moltaro.Work.Hosting;
using Moltaro.Work.PostgreSql;
using Npgsql;

namespace Moltaro.Work.Samples.DeadItems;

// Telling the application of every dead item, in the frame of 04: the handler of a run queue keeps a run record in the
// application's table, and its HandleDeadAsync makes the record failed, with the reason, for every run that becomes
// dead. The application starts two exports in one transaction; the handler gives up one and fails the other until the
// queue's attempt limit. The report of each makes its record failed, and the sample prints both records.
internal static class ReportingDeadItems
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        using IHost app = CreateApplication(connectionString);

        await app.Services.GetRequiredService<IWorkStore>().ApplySchemaAsync(cancellationToken);
        await app.StartAsync(cancellationToken);

        WorkClient client = app.Services.GetRequiredService<WorkClient>();
        NpgsqlDataSource dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
        long north;
        long south;

        // Code of the application, such as an API endpoint: each export is a run record and a run item, written in one
        // transaction, so that a record exists exactly when its run does.
        await using (NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            WorkTransaction work = client.Join(transaction);
            north = await StartExportAsync(work, transaction, "north", cancellationToken);
            south = await StartExportAsync(work, transaction, "south", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);
        }

        // The report that leaves no export running stops the application. The sample waits at most 30 seconds for it,
        // far more than it needs, so that it never hangs.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));

        await app.WaitForShutdownAsync(deadline.Token);

        await PrintRecordAsync(dataSource, north, cancellationToken);
        await PrintRecordAsync(dataSource, south, cancellationToken);
    }

    // The application of 04, with a worker of partner exports. The queue's attempt limit is 2, so the export that keeps
    // failing is dead after its second attempt.
    private static IHost CreateApplication(string connectionString)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();

        builder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);
        builder.Services.AddSignalHost(options =>
        {
            options.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
            options.Token = RandomNumberGenerator.GetHexString(32);
        });
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        builder.Services.AddWork(services => new PostgreSqlWorkStore(services.GetRequiredService<NpgsqlDataSource>()));

        // The handler gets the attempts of the queue's items and the reports of its dead items; AddWorkWorker needs
        // nothing more for the reports.
        builder.Services.AddWorkWorker<PartnerExportHandler>(Queues.PartnerExports);

        return builder.Build();
    }

    // Enqueues an export to partner and writes its run record, running, in the same transaction.
    private static async Task<long> StartExportAsync(
        WorkTransaction work,
        NpgsqlTransaction transaction,
        string partner,
        CancellationToken cancellationToken)
    {
        WorkEnqueueResult run = await work.EnqueueAsync(
            Queues.PartnerExports,
            payload: partner,
            cancellationToken: cancellationToken);

        await using var record = new NpgsqlCommand(
            "INSERT INTO sample_run (item_id, partner, state) VALUES (@item_id, @partner, 'running')",
            transaction.Connection,
            transaction);
        record.Parameters.AddWithValue("item_id", run.ItemId);
        record.Parameters.AddWithValue("partner", partner);

        await record.ExecuteNonQueryAsync(cancellationToken);

        Console.WriteLine($"Started the export to {partner}: item {run.ItemId}, its run record running.");

        return run.ItemId;
    }

    // One line per run record. A reason that is the text of an exception has many lines, of which the first says what
    // failed.
    private static async Task PrintRecordAsync(NpgsqlDataSource dataSource, long itemId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand read = dataSource.CreateCommand(
            "SELECT partner, state, reason FROM sample_run WHERE item_id = @item_id");
        read.Parameters.AddWithValue("item_id", itemId);

        await using NpgsqlDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        string partner = reader.GetString(0);
        string state = reader.GetString(1);
        string reason = reader.IsDBNull(2) ? "" : reader.GetString(2).ReplaceLineEndings("\n").Split('\n')[0];

        Console.WriteLine($"Run record of the export to {partner}: {state}, \"{reason}\".");
    }
}
