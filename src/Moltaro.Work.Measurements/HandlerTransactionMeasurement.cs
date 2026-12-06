using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Moltaro.Signals;
using Moltaro.Work.Measurements.Counting;
using Moltaro.Work.Measurements.Databases;

namespace Moltaro.Work.Measurements;

// What finishing a short item costs on one provider with the queue's HandleInTransaction off and on: a coalescing queue
// whose handler adds one to a row of an application table, Items items drained by one worker of Lanes lanes. Off, the
// handler opens a connection of the same data source and a transaction of its own; on, it writes in the worker's. It
// counts on the client, per item: the connections opened, through a data source that wraps the provider's; the
// commands, as the conformance suite counts them; the begins and commits, by a store that counts them per operation
// and by the handler for its own; and the items per second. The round trips follow from the counts by the driver's
// rule: a command is one, whatever its statements; a commit is one; a begin is one where the driver sends it alone;
// and an opened connection is one where the driver resets it with a request of its own.
internal static class HandlerTransactionMeasurement
{
    private const int Items = 5000;

    private const int Lanes = 20;

    // The rows that one INSERT of the application table adds, within SQL Server's limit of 1,000 rows of VALUES.
    private const int RowsPerInsert = 1000;

    // The longest that a drain may take before the measurement ends with a TimeoutException instead of holding the run.
    private static readonly TimeSpan Bound = TimeSpan.FromHours(1);

    public static async Task RunAsync(MeasuredDatabase database, ISignals signals, CancellationToken cancellationToken)
    {
        await CreateTableAsync(database, cancellationToken);

        string off = await DrainAsync(database, signals, handleInTransaction: false, cancellationToken);
        ProviderMeasurement.Write(
            string.Create(
                CultureInfo.InvariantCulture,
                $"The handler's transaction off, {Items:N0} items of a coalescing queue whose handler updates one row in a connection and a transaction of its own, one worker of {Lanes} lanes"),
            off);

        string on = await DrainAsync(database, signals, handleInTransaction: true, cancellationToken);
        ProviderMeasurement.Write("The handler's transaction on, the same items, the handler updating its row in the worker's transaction", on);

        string begin = database.SendsBeginAlone
            ? "one per statement, begin and commit: the driver sends a begin and a commit as requests of their own"
            : "one per statement and commit: the driver sends a BEGIN with the transaction's first command";
        string reset = database.ResetsWhenOpened
            ? ", and one per connection, which the driver resets with a request of its own when it takes it from the pool"
            : ", and none for a connection, whose reset the driver sends with its next request";
        ProviderMeasurement.Write("Round trips", begin + reset);
    }

    // The application's table, with a row of total 0 for the key of each item.
    private static async Task CreateTableAsync(MeasuredDatabase database, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.DataSource.OpenConnectionAsync(cancellationToken);
        await ExecuteAsync(connection, "CREATE TABLE measurements_total (customer varchar(50) NOT NULL PRIMARY KEY, total int NOT NULL)", cancellationToken);

        for (int first = 0; first < Items; first += RowsPerInsert)
        {
            var insert = new StringBuilder("INSERT INTO measurements_total (customer, total) VALUES ");

            for (int customer = first; customer < first + RowsPerInsert; customer++)
            {
                insert.Append(CultureInfo.InvariantCulture, $"{(customer == first ? "" : ", ")}('{Key(customer)}', 0)");
            }

            await ExecuteAsync(connection, insert.ToString(), cancellationToken);
        }
    }

    // Enqueues the items and drains them with a worker whose store, handler and data source count, from the worker's
    // start until it has stopped, so that the counts hold everything it sent. Each row of the table is then 1: every
    // item ran once and its write committed once. Returns the counts per item and the items per second.
    private static async Task<string> DrainAsync(MeasuredDatabase database, ISignals signals, bool handleInTransaction, CancellationToken cancellationToken)
    {
        string option = handleInTransaction ? "on" : "off";
        var queue = new WorkQueue(
            $"measurements-handler-transaction-{option}-{Guid.NewGuid():N}",
            WorkShapeEnum.Coalescing,
            new WorkQueueOptions { HandleInTransaction = handleInTransaction });

        var connections = new Counter();
        var commands = new Counter();
        var begins = new Counter();
        var commits = new Counter();

        await using var dataSource = new CountingDataSource(database.DataSource, connections);
        var client = new WorkClient(new CountingWorkStore(database.CreateStore(dataSource), begins, commits), signals);
        var handler = new UpdatingHandler(dataSource, begins, commits);

        await ResetTableAsync(database, cancellationToken);
        await EnqueueAsync(database, client, queue, cancellationToken);

        TimeSpan elapsed;

        using (database.CountCommands(commands))
        {
            long startedAt = Stopwatch.GetTimestamp();
            await using RunningWorker worker = RunningWorker.Start(client, queue, handler, new WorkWorkerOptions { Lanes = Lanes });
            await worker.WaitForCompletedAsync(Items, cancellationToken).WaitAsync(Bound, cancellationToken);
            elapsed = Stopwatch.GetElapsedTime(startedAt);
        }

        await CheckTableAsync(database, cancellationToken);

        long roundTrips = commands.Value
            + commits.Value
            + (database.SendsBeginAlone ? begins.Value : 0)
            + (database.ResetsWhenOpened ? connections.Value : 0);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"per item {PerItem(connections.Value)} connections, {PerItem(roundTrips)} round trips, {PerItem(commands.Value)} statements, {PerItem(begins.Value)} begins, {PerItem(commits.Value)} commits; {Items / elapsed.TotalSeconds:N0} items per second");
    }

    private static async Task ResetTableAsync(MeasuredDatabase database, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.DataSource.OpenConnectionAsync(cancellationToken);
        await ExecuteAsync(connection, "UPDATE measurements_total SET total = 0", cancellationToken);
    }

    // One transaction enqueues every item and commits, through the provider's data source, which counts nothing, and
    // before the worker starts, so that its first look finds them all.
    private static async Task EnqueueAsync(MeasuredDatabase database, WorkClient client, WorkQueue queue, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.DataSource.OpenConnectionAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        WorkTransaction work = client.Join(transaction);

        for (int customer = 0; customer < Items; customer++)
        {
            await work.EnqueueAsync(queue, key: Key(customer), cancellationToken: cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task CheckTableAsync(MeasuredDatabase database, CancellationToken cancellationToken)
    {
        await using DbConnection connection = await database.DataSource.OpenConnectionAsync(cancellationToken);
        await using DbCommand count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM measurements_total WHERE total = 1";
        long once = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

        if (once != Items)
        {
            throw new InvalidOperationException($"{once} rows of {Items} were updated once.");
        }
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Key(int customer)
    {
        return string.Create(CultureInfo.InvariantCulture, $"customer-{customer}");
    }

    private static string PerItem(long count)
    {
        return ((double)count / Items).ToString("F2", CultureInfo.InvariantCulture);
    }
}
