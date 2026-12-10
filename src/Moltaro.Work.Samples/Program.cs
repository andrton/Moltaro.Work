using Moltaro.Work.Samples;
using Moltaro.Work.Samples.BatchEnqueue;
using Moltaro.Work.Samples.BatchHandler;
using Moltaro.Work.Samples.DeadItems;
using Moltaro.Work.Samples.Defer;
using Moltaro.Work.Samples.Deployment;
using Moltaro.Work.Samples.EfCore;
using Moltaro.Work.Samples.Enqueue;
using Moltaro.Work.Samples.GenericHost;
using Moltaro.Work.Samples.HandlerTransaction;
using Moltaro.Work.Samples.LogsAndRuns;
using Moltaro.Work.Samples.Metrics;
using Moltaro.Work.Samples.Recurring;
using Moltaro.Work.Samples.Retries;
using Moltaro.Work.Samples.Scopes;
using Moltaro.Work.Samples.Start;
using Moltaro.Work.Samples.WakeWithoutEnqueue;
using Moltaro.Work.Samples.Worker;

// "dotnet run" runs every sample of intended use once, in the order of their numbered folders. From 02 on the samples
// use PostgreSQL.
Console.WriteLine("== 01 Declaring queues and a handler");
DeclaringQueues.Run();

string? connectionString = Environment.GetEnvironmentVariable("MOLTARO_WORK_POSTGRESQL");

if (string.IsNullOrEmpty(connectionString))
{
    Console.WriteLine();
    Console.WriteLine(
        "The samples from 02 on use PostgreSQL 15 or later: set MOLTARO_WORK_POSTGRESQL to the connection string of a "
        + "database where they may create their tables. Only 01 ran, which needs no database.");

    return;
}

// The tables the application has before it uses the library, which the samples' business writes change.
await ApplicationTables.CreateWhereMissingAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 02 Enqueueing in a transaction");
await EnqueueInTransaction.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 03 A worker without a host");
await WorkerWithoutHost.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 04 A worker in a generic host");
await GenericHostWorker.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 05 Retries, dead items and requeue");
await RetriesAndRequeue.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 06 Logs and runs");
await LogsAndRuns.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 07 Scoped items");
await ScopedItems.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 08 A deployment of two processes");
await TwoProcesses.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 09 Enqueueing with EF Core");
await EnqueueWithEfCore.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 10 Recurring work");
await RecurringWork.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 11 Metrics");
await CollectingMetrics.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 12 Deferring work");
await DeferringWork.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 13 Reporting dead items");
await ReportingDeadItems.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 14 The handler's transaction");
await WorkInOneTransaction.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 15 A wake without an enqueue");
await WakingWithoutEnqueue.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 16 A batch handler");
await HandlingInBatches.RunAsync(connectionString, CancellationToken.None);

Console.WriteLine();
Console.WriteLine("== 17 A batch enqueue");
await EnqueueingABatch.RunAsync(connectionString, CancellationToken.None);
