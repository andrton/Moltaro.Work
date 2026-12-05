using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Moltaro.Work.Samples.DeadItems;

// The handler of partner exports, resolved in a service scope of its own for every attempt and for every report of a
// dead item. The payload names the partner. The run record of an export, a row of the application's table sample_run,
// is running from the transaction that started the export until the handler completes the export, which makes it
// done, or the report of the dead export makes it failed, with the reason. The report comes for every export that
// becomes dead: given up by its handler, failed at its attempt limit, or dead without its handler after the worker of
// its last attempt crashed. So no record stays running. Because the sample ends when no export runs, a report that
// leaves none running stops the application.
internal sealed class PartnerExportHandler(NpgsqlDataSource dataSource, IHostApplicationLifetime lifetime) : IWorkHandler
{
    public async Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        string partner = item.Payload!;

        // The partner north rejects the format of the export, which no further attempt changes.
        if (partner == "north")
        {
            Console.WriteLine($"Export to {partner}, attempt {item.Attempt}: the partner rejects its format.");

            return WorkHandlerResult.GiveUp("The partner north rejects the format of the export.");
        }

        // The server of the partner south refuses every connection, so each attempt fails until the attempt limit.
        if (partner == "south")
        {
            Console.WriteLine($"Export to {partner}, attempt {item.Attempt}: the partner's server refuses the connection.");

            throw new InvalidOperationException("The server of the partner south refused the connection.");
        }

        await SetRecordAsync(item.Id, "done", reason: null, cancellationToken);

        return WorkHandlerResult.Completed;
    }

    // Called at least once for every dead export, so it is idempotent: making a failed record failed again does no
    // harm. When it throws, the worker calls it again after the report's lease.
    public async Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken)
    {
        await SetRecordAsync(item.Id, "failed", reason, cancellationToken);

        Console.WriteLine($"The export to {item.Payload} is dead after attempt {item.Attempt}: its run record is failed.");

        await using NpgsqlCommand running = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM sample_run WHERE state = 'running')");

        if (await running.ExecuteScalarAsync(cancellationToken) is false)
        {
            lifetime.StopApplication();
        }
    }

    // The application's own write: the run record of the export of item itemId.
    private async Task SetRecordAsync(long itemId, string state, string? reason, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand write = dataSource.CreateCommand(
            "UPDATE sample_run SET state = @state, reason = @reason WHERE item_id = @item_id");
        write.Parameters.AddWithValue("state", state);
        write.Parameters.AddWithValue("reason", (object?)reason ?? DBNull.Value);
        write.Parameters.AddWithValue("item_id", itemId);

        await write.ExecuteNonQueryAsync(cancellationToken);
    }
}
