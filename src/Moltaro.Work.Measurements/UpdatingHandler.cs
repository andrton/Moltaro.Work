using System.Data;
using System.Data.Common;
using Moltaro.Work.Measurements.Counting;

namespace Moltaro.Work.Measurements;

// The handler of the measurement of the handler's transaction, a short item whose work is one write to the store's
// database: it adds one to its item's row of the application's table and completes. In a queue whose
// HandleInTransaction is off it opens a connection of the data source and a transaction of its own, at READ COMMITTED
// as the worker's, and counts their begin and commit; in a queue whose option is on it writes in item.Transaction, whose
// begin and commit the store counts. The worker runs it on its lanes at once, so it counts on any thread.
internal sealed class UpdatingHandler : IWorkHandler
{
    private const string Update = "UPDATE measurements_total SET total = total + 1 WHERE customer = @customer";

    private readonly DbDataSource _dataSource;

    private readonly Counter _begins;

    private readonly Counter _commits;

    public UpdatingHandler(DbDataSource dataSource, Counter begins, Counter commits)
    {
        _dataSource = dataSource;
        _begins = begins;
        _commits = commits;
    }

    public async Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        if (item.Transaction is { } transaction)
        {
            await UpdateAsync(transaction.Connection, transaction.DbTransaction, item.Key!, cancellationToken);

            return WorkHandlerResult.Completed;
        }

        await using DbConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using DbTransaction own = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        _begins.Add();

        await UpdateAsync(connection, own, item.Key!, cancellationToken);

        await own.CommitAsync(cancellationToken);
        _commits.Add();

        return WorkHandlerResult.Completed;
    }

    private static async Task UpdateAsync(DbConnection connection, DbTransaction transaction, string customer, CancellationToken cancellationToken)
    {
        await using DbCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = Update;

        DbParameter parameter = update.CreateParameter();
        parameter.ParameterName = "@customer";
        parameter.Value = customer;
        update.Parameters.Add(parameter);

        await update.ExecuteNonQueryAsync(cancellationToken);
    }
}
