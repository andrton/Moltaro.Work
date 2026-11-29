using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Moltaro.Signals;
using Moltaro.Work.PostgreSql;
using Npgsql;

namespace Moltaro.Work.Samples.EfCore;

// Sending work from an application on EF Core, whose DbContext retries transient failures through an execution
// strategy. The unit of work begins the transaction of its DbContext, joins it once, passes the WorkTransaction along
// with the DbContext to the code that writes and enqueues, and commits and wakes where it began. The execution
// strategy may run the whole unit again after a transient failure, so each run of the unit makes a DbContext, a
// transaction and a WorkTransaction of its own.
internal static class EnqueueWithEfCore
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);

        // The signals of the process, as in 02.
        var signalOptions = new SignalHostOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Token = RandomNumberGenerator.GetHexString(32),
        };

        await using var signals = new SignalHost(signalOptions);

        var client = new WorkClient(new PostgreSqlWorkStore(dataSource), signals);

        // EF Core over the application's data source, retrying transient failures of the database.
        DbContextOptions<ShopContext> options = new DbContextOptionsBuilder<ShopContext>()
            .UseNpgsql(dataSource, npgsql => npgsql.EnableRetryOnFailure())
            .Options;

        await using var shop = new ShopContext(options);
        IExecutionStrategy strategy = shop.Database.CreateExecutionStrategy();

        try
        {
            await strategy.ExecuteAsync(
                async token =>
                {
                    // The unit of work. A DbContext of its own for each run, so that a run again starts from nothing.
                    await using var unit = new ShopContext(options);
                    await using IDbContextTransaction transaction = await unit.Database.BeginTransactionAsync(token);

                    // Joined once, where the transaction begins.
                    WorkTransaction work = client.Join(transaction.GetDbTransaction());

                    long orderId = await PlaceOrderAsync(unit, work, "customer-7", 49.90m, token);

                    // Committed where it began, and then the workers are woken.
                    await transaction.CommitAsync(token);
                    await work.WakeAsync(token);

                    Console.WriteLine($"Committed order {orderId} and the item of its totals; the workers are woken.");
                },
                cancellationToken);
        }
        catch (NotSupportedException exception)
        {
            Console.WriteLine($"Stops here: {exception.Message}");
        }
    }

    // Code of the application inside the unit of work, which may lie deep in its call stack: it gets the DbContext and
    // the WorkTransaction of the unit, and writes and enqueues in the one transaction. Returns the order's id.
    private static async Task<long> PlaceOrderAsync(
        ShopContext shop,
        WorkTransaction work,
        string customer,
        decimal amount,
        CancellationToken cancellationToken)
    {
        var order = new Order { Customer = customer, Amount = amount };
        shop.Orders.Add(order);

        // The order is written in the unit's transaction, and the id that the database assigned is read back.
        await shop.SaveChangesAsync(cancellationToken);

        Console.WriteLine($"Saved order {order.Id} through EF Core, in a transaction not committed yet.");

        WorkEnqueueResult enqueued = await work.EnqueueAsync(
            Queues.OrderTotals,
            key: $"order-{order.Id}",
            cancellationToken: cancellationToken);

        Console.WriteLine($"Enqueued the totals of order {order.Id} in the same transaction: {enqueued.Status}, item {enqueued.ItemId}.");

        return order.Id;
    }
}
