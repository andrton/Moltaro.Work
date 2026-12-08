using Npgsql;

namespace Moltaro.Work.Samples.BatchHandler;

// The application's orders: the quantity of each line and the total quantity of each order, in the application's
// tables. One object of the container, over the application's data source.
internal sealed class Orders(NpgsqlDataSource dataSource)
{
    // Released once per change applied, so that the sample can wait for the changes it committed.
    private readonly SemaphoreSlim _applied = new(0);

    // Applies the changes of one order's lines, in their order, and totals the order once, in one transaction. False
    // when another transaction holds a line or the total of the order for more than a second, which writes nothing, so
    // that the caller tries the order again later.
    public async Task<bool> TryApplyAsync(long order, IEnumerable<LineChange> changes, CancellationToken cancellationToken)
    {
        LineChange[] lines = [.. changes];
        int total;

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            await using (var lockTimeout = new NpgsqlCommand("SET LOCAL lock_timeout = '1s'", connection, transaction))
            {
                await lockTimeout.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (LineChange line in lines)
            {
                await using var write = new NpgsqlCommand(
                    "INSERT INTO sample_order_line (order_id, line, quantity) VALUES (@order, @line, @quantity) "
                    + "ON CONFLICT (order_id, line) DO UPDATE SET quantity = excluded.quantity",
                    connection,
                    transaction);
                write.Parameters.AddWithValue("order", order);
                write.Parameters.AddWithValue("line", line.Line);
                write.Parameters.AddWithValue("quantity", line.Quantity);

                await write.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var totalize = new NpgsqlCommand(
                "INSERT INTO sample_order_quantity (order_id, quantity) "
                + "SELECT @order, sum(quantity) FROM sample_order_line WHERE order_id = @order "
                + "ON CONFLICT (order_id) DO UPDATE SET quantity = excluded.quantity RETURNING quantity",
                connection,
                transaction))
            {
                totalize.Parameters.AddWithValue("order", order);
                total = (int)(await totalize.ExecuteScalarAsync(cancellationToken))!;
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return false;
        }

        Console.WriteLine($"Order {order}: {lines.Length} changes of its lines applied; its total quantity is {total}.");
        _applied.Release(lines.Length);

        return true;
    }

    // Completes once count changes have been applied since the application started.
    public async Task WaitForChangesAsync(int count, CancellationToken cancellationToken)
    {
        for (int applied = 0; applied < count; applied++)
        {
            await _applied.WaitAsync(cancellationToken);
        }
    }

    // Removes the lines and the totals of orders, which an earlier run of the samples left.
    public async Task RemoveAsync(long[] orders, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand remove = dataSource.CreateCommand(
            "DELETE FROM sample_order_line WHERE order_id = ANY(@orders); "
            + "DELETE FROM sample_order_quantity WHERE order_id = ANY(@orders)");
        remove.Parameters.AddWithValue("orders", orders);

        await remove.ExecuteNonQueryAsync(cancellationToken);
    }
}
