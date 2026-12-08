using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moltaro.Signals.Hosting;
using Moltaro.Work.Hosting;
using Moltaro.Work.PostgreSql;
using Npgsql;

namespace Moltaro.Work.Samples.BatchHandler;

// Many small items in one call, in the frame of 04: a log item per change of an order line, and a batch handler that
// gets up to 50 of them at a time, applies the changes of each order together and totals the order once. The
// application commits five changes of the lines of two orders in one transaction; the worker takes them in one claim,
// hands them to one call and writes their five outcomes in one command.
internal static class HandlingInBatches
{
    // The orders of the sample, whose lines and totals an earlier run left.
    private static readonly long[] SampleOrders = [17, 18];

    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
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

        // The application's orders, which the handler of each batch gets.
        builder.Services.AddSingleton<Orders>();

        // At most 50 items in one call.
        try
        {
            builder.Services.AddWorkBatchWorker<OrderLinesHandler>(Queues.OrderLineChanges, options => options.BatchSize = 50);
        }
        catch (NotSupportedException)
        {
            Console.WriteLine("Stops here: the worker of a batch handler is not implemented yet.");

            return;
        }

        using IHost app = builder.Build();

        await app.Services.GetRequiredService<IWorkStore>().ApplySchemaAsync(cancellationToken);

        Orders orders = app.Services.GetRequiredService<Orders>();
        await orders.RemoveAsync(SampleOrders, cancellationToken);

        await app.StartAsync(cancellationToken);

        // Code of the application, such as an API endpoint that saved an order form: five changes of the lines of
        // orders 17 and 18, the first line of order 17 twice, each a log item with the change as its payload.
        LineChange[] changes =
        [
            new(Order: 17, Line: 1, Quantity: 2),
            new(Order: 17, Line: 2, Quantity: 1),
            new(Order: 18, Line: 1, Quantity: 4),
            new(Order: 17, Line: 1, Quantity: 3),
            new(Order: 18, Line: 2, Quantity: 1),
        ];

        WorkClient client = app.Services.GetRequiredService<WorkClient>();
        NpgsqlDataSource dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();

        await using (NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            WorkTransaction work = client.Join(transaction);

            foreach (LineChange change in changes)
            {
                await work.EnqueueAsync(Queues.OrderLineChanges, payload: change.ToPayload(), cancellationToken: cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);
        }

        Console.WriteLine($"Committed {changes.Length} changes of the lines of orders 17 and 18.");

        // The sample waits at most 30 seconds for the changes, far more than it needs, so that it never hangs.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));

        await orders.WaitForChangesAsync(changes.Length, deadline.Token);
        await app.StopAsync(cancellationToken);

        Console.WriteLine("The application stopped, and its worker with it.");
    }
}
