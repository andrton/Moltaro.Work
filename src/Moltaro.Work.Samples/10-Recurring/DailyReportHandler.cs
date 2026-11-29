using Npgsql;

namespace Moltaro.Work.Samples.Recurring;

// The handler of daily-reports: it writes the report its key names, then enqueues its own key with a delay, for the
// next time. The item is held while the handler runs, so that enqueue marks it to run again: once this run completed,
// the item is waiting again, due after the delay. A log or run key could not do this: while its item runs it still
// holds the key, so an enqueue of the same key reports KeyActive and adds nothing.
internal sealed class DailyReportHandler(WorkClient client, NpgsqlDataSource dataSource, TimeSpan nextRun) : IWorkHandler
{
    public async Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Writing the report {item.Key}, item {item.Id}, attempt {item.Attempt}.");

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        WorkTransaction work = client.Join(transaction);
        WorkEnqueueResult next = await work.EnqueueAsync(
            Queues.DailyReports,
            key: item.Key,
            delay: nextRun,
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await work.WakeAsync(cancellationToken);

        Console.WriteLine($"Scheduled the next report of {item.Key} in {nextRun}: {next.Status}, item {next.ItemId}.");

        return WorkHandlerResult.Completed;
    }
}
