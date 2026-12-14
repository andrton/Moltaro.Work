# Moltaro.Work

Durable background work for .NET, kept in the application's own PostgreSQL, SQL Server or
MySQL database. An item is enqueued in the transaction of the business write that creates it,
and workers in the application's processes run its handler.

The library owns the machinery that every feature would otherwise build again:

- claims under a lease with a fence;
- retries with a backoff;
- dead items;
- retention;
- waking without a polling loop.

Moltaro.Work 1.0 runs on .NET 10. Update all Moltaro.Work packages in a process together.

## Which packages

A provider brings the core, and the core brings
[Moltaro.Signals](https://github.com/andrton/Moltaro.Signals), which wakes the workers.

| Process | Packages |
| --- | --- |
| In a .NET generic host | The provider of its database, `Moltaro.Work.Hosting` and `Moltaro.Signals.Hosting` |
| Without a generic host | The provider of its database |

```bash
dotnet add package Moltaro.Work.PostgreSql
dotnet add package Moltaro.Work.Hosting
dotnet add package Moltaro.Signals.Hosting
```

On SQL Server or MySQL, `Moltaro.Work.SqlServer` or `Moltaro.Work.MySql` takes the place of the
first.

## Databases

- **PostgreSQL** 15 or later, in a database encoded in UTF8.
- **SQL Server** 2019 or later, or Azure SQL Database, with READ_COMMITTED_SNAPSHOT ON.
- **MySQL** 8.4 or later, not MariaDB, with InnoDB tables and, where binary logging is on,
  row-based logging. The store's database user needs the right CREATE TEMPORARY TABLES, and so
  does a user through which the application enqueues a batch.

A worker checks its database before its first claim, and refuses one whose schema version or
settings do not fit. The guide's
[checklists](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md#before-you-start)
say what else each database needs. A database of 0.1 is brought to schema version 2, by
`ApplySchemaAsync` or by the script of version 2, before the workers of 0.2 or later start: see
[Upgrading from 0.1](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md#upgrading-from-01).
An upgrade updates every Moltaro.Work package of a process together, as the guide's
[Upgrading](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md#upgrading) says.

### PostgreSQL performance

For frequent short jobs, we recommend enabling Npgsql automatic preparation on the
worker's data source. Start with `Max Auto Prepare=50;Auto Prepare Min Usages=3`
in its connection string. Keep connection reset enabled. This setting also affects
other queries sharing the pool. See [Prepared statements for PostgreSQL](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md#prepared-statements-for-postgresql)
for how to compare warmed-up runs.

## Use

A queue is declared once, and a handler runs its items. This queue holds one item per price
list, however often its prices change, and its handler reads the list's current prices.

The handler of its items:

- It may run more than once for an item, so it is idempotent.
- Besides `Completed`, it can return `WorkHandlerResult.Retry(reason)`,
  `WorkHandlerResult.GiveUp(reason)` or `WorkHandlerResult.Defer(delay)`.
- Its optional `HandleDeadAsync` is called for each item that becomes dead, with the exceptions
  that the guide's
  [Reporting a dead item](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md#reporting-a-dead-item)
  names.

This one, from a sample, stops the application once its item ran:

```csharp
internal static class Queues
{
    public static readonly WorkQueue PriceLists = new("price-lists", WorkShapeEnum.Coalescing);
}
```

```csharp
internal sealed class PriceListHandler(IHostApplicationLifetime lifetime) : IWorkHandler
{
    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Recomputing {item.Key}, attempt {item.Attempt}; then the application stops.");

        lifetime.StopApplication();

        return Task.FromResult(WorkHandlerResult.Completed);
    }
}
```

Under the queue's option `HandleInTransaction` the handler writes in a transaction that the
worker begins for its attempt. Its writes in that transaction commit only together with the
outcome of its attempt, as the guide's
[The handler's transaction](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md#the-handlers-transaction)
says.

In a generic host, the process registers the signal host, the store over the application's data
source, and a worker of the queue, and applies the schema before the host runs:

```csharp
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moltaro.Signals.Hosting;
using Moltaro.Work;
using Moltaro.Work.Hosting;
using Moltaro.Work.PostgreSql;
using Npgsql;

HostApplicationBuilder builder = Host.CreateApplicationBuilder();

// The signal host first, so that its port is bound before the worker starts.
builder.Services.AddSignalHost(options =>
{
    options.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
    options.Token = RandomNumberGenerator.GetHexString(32);
});

// The application's data source, which the container creates and disposes, and the store over it.
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddWork(services => new PostgreSqlWorkStore(services.GetRequiredService<NpgsqlDataSource>()));

// One worker of the queue, with two handlers at once; each item gets a service scope and a handler of its own.
builder.Services.AddWorkWorker<PriceListHandler>(Queues.PriceLists, options => options.Lanes = 2);

using IHost app = builder.Build();

// The schema of Moltaro.Work, applied where it is missing or older through the container's store, before
// the start runs the worker.
await app.Services.GetRequiredService<IWorkStore>().ApplySchemaAsync(cancellationToken);

await app.StartAsync(cancellationToken);
```

The application enqueues in the transaction of its business write, commits it, then calls
`WakeAsync`. For [delayed work](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md#when-a-committed-enqueue-wakes-a-worker)
the client arranges a wake at the earliest due time. The item exists only if the transaction commits.

```csharp
WorkClient client = app.Services.GetRequiredService<WorkClient>();
NpgsqlDataSource dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();

await using (NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken))
await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken))
{
    WorkTransaction work = client.Join(transaction);
    WorkEnqueueResult enqueued = await work.EnqueueAsync(
        Queues.PriceLists,
        key: "price-list-3",
        cancellationToken: cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    await work.WakeAsync(cancellationToken);
}
```

One process runs the signal host of Moltaro.Signals, and every other process that enqueues or
runs workers registers a signal client of it. `WorkClient.WakeAsync` wakes a queue without an
enqueue, for work that a process which could not wake the workers committed.

For many small items, a batch handler takes up to `BatchSize` items in one call, for one claim
and one outcome command per batch. `EnqueueAsync` of a list writes many items in one command. The
guide's [Batch handlers](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md#batch-handlers)
and [A batch enqueue](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md#a-batch-enqueue)
say when each pays.

## Documentation

The links below go to the repository on GitHub at `v1.0.3`, the tag of this version. The
explanations are pages of GitHub Pages, which show the latest `main`.

- [README](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/README.md): the
  [quick start](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/README.md#quick-start),
  [the three shapes](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/README.md#the-three-shapes),
  [the samples](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/README.md#samples),
  [performance](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/README.md#performance) and
  [limitations](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/README.md#limitations).
- [Guide](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/guide.md): what each database
  needs, the options and their defaults, the handler's rules, deployment, the log lines and the
  metrics.
- [Concept](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/concept.md): where the
  library comes from, its shapes and rules, decisions, non-goals and quality bar; the authority
  for what it guarantees.
- [Storage](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/docs/storage.md): the provider
  contract and what the schema of each database means.
- [Samples](https://github.com/andrton/Moltaro.Work/tree/v1.0.3/src/Moltaro.Work.Samples): each
  folder one sample, read in order.
- Explanations, as pages, the first five animated:
  - [The three shapes](https://andrton.github.io/Moltaro.Work/explanations/shapes.html)
  - [How an item is claimed, leased and fenced](https://andrton.github.io/Moltaro.Work/explanations/claim-lease-fence.html)
  - [How a worker wakes without polling](https://andrton.github.io/Moltaro.Work/explanations/waking.html)
  - [How a handler's writes commit with its item](https://andrton.github.io/Moltaro.Work/explanations/handler-transaction.html)
  - [How a worker runs a batch](https://andrton.github.io/Moltaro.Work/explanations/batches.html)
  - [How the library is built](https://andrton.github.io/Moltaro.Work/explanations/architecture.html)

## License

[Apache License 2.0](https://github.com/andrton/Moltaro.Work/blob/v1.0.3/LICENSE)
