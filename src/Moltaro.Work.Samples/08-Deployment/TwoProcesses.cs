using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moltaro.Signals;
using Moltaro.Signals.Hosting;
using Moltaro.Work.Hosting;
using Moltaro.Work.PostgreSql;
using Npgsql;

namespace Moltaro.Work.Samples.Deployment;

// A deployment of two processes, as two generic hosts in one run. The worker service holds the one signal host of the
// deployment, reachable by the other processes, and runs the worker. The web application reaches that host through a
// signal client, enqueues and wakes. Every process of a deployment but the one with the host registers a client.
internal static class TwoProcesses
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        // The shared token of the deployment, which the host and every client are configured with.
        string token = RandomNumberGenerator.GetHexString(32);

        // The longest the sample waits for the client to connect and for the item to be handled.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            // The worker service: the reachable signal host, the store and the client, and the worker of the queue.
            HostApplicationBuilder workerBuilder = Host.CreateApplicationBuilder();
            workerBuilder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);
            workerBuilder.Services.AddSignalHost(options =>
            {
                // In production a fixed address and port that the other processes are configured with; here the
                // loopback address and a port the system chooses.
                options.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
                options.Token = token;
            });
            workerBuilder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
            workerBuilder.Services.AddWork(services => new PostgreSqlWorkStore(services.GetRequiredService<NpgsqlDataSource>()));
            workerBuilder.Services.AddWorkWorker<ShippingLabelHandler>(Queues.ShippingLabels);

            using IHost workerService = workerBuilder.Build();

            await workerService.StartAsync(deadline.Token);

            EndPoint hostEndPoint = workerService.Services.GetRequiredService<SignalHost>().LocalEndPoint!;

            Console.WriteLine($"The worker service started, with the signal host of the deployment on {hostEndPoint}.");

            // The web application: a signal client of that host, and the store and client to enqueue with. Without a
            // reachable signal host its wakes reach no worker, and the workers still find its items, but only at their
            // idle bound.
            HostApplicationBuilder webBuilder = Host.CreateApplicationBuilder();
            webBuilder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);
            webBuilder.Services.AddSignalClient(options =>
            {
                options.HostEndPoint = hostEndPoint;
                options.Token = token;
            });
            webBuilder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
            webBuilder.Services.AddWork(services => new PostgreSqlWorkStore(services.GetRequiredService<NpgsqlDataSource>()));

            using IHost webApplication = webBuilder.Build();

            // The sample waits for the client to connect, so that the wake of its first commit reaches the host. An
            // application does not wait: a wake that finds no connection is covered by the idle bound.
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SignalClient signalClient = webApplication.Services.GetRequiredService<SignalClient>();
            signalClient.StateChanged += (_, changed) =>
            {
                if (changed.State == SignalConnectionStateEnum.Connected)
                {
                    connected.TrySetResult();
                }
            };

            await webApplication.StartAsync(deadline.Token);
            await connected.Task.WaitAsync(deadline.Token);

            Console.WriteLine("The web application started, and its signal client is connected to the host.");

            // Code of the web application, such as an endpoint that placed order 21.
            await PlaceOrderAsync(webApplication.Services, deadline.Token);

            // The handler stops the worker service once it has handled the item.
            await workerService.WaitForShutdownAsync(deadline.Token);
            await webApplication.StopAsync(deadline.Token);

            Console.WriteLine("Both processes stopped.");
        }
        catch (NotSupportedException exception)
        {
            Console.WriteLine($"Stops here: {exception.Message}");
        }
    }

    private static async Task PlaceOrderAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        WorkClient client = services.GetRequiredService<WorkClient>();
        NpgsqlDataSource dataSource = services.GetRequiredService<NpgsqlDataSource>();

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        WorkTransaction work = client.Join(transaction);
        WorkEnqueueResult enqueued = await work.EnqueueAsync(Queues.ShippingLabels, key: "order-21", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // The wake goes through the client to the host in the worker service, which wakes its worker.
        await work.WakeAsync(cancellationToken);

        Console.WriteLine($"The web application committed order 21: {enqueued.Status}, item {enqueued.ItemId}.");
    }
}
