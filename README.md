# Moltaro.Work

Durable background work for .NET on PostgreSQL, SQL Server and MySQL: enqueue in your own
transaction, coalesce work per key, claim with leases and fencing, retry with backoff and
dead items, clean up by retention, wake at once with
[Moltaro.Signals](https://github.com/andrton/Moltaro.Signals).

## Status

In development and not released yet. The first release is planned as version 0.1.0.

It runs on .NET 10, with one of these databases:

- PostgreSQL 15 or later, in a UTF8 database;
- SQL Server 2019 or later, or Azure SQL Database, with READ_COMMITTED_SNAPSHOT on;
- MySQL 8.4 or later (not MariaDB), with row-based binary logging where binary logging is on.

What each database needs is in [storage](docs/storage.md).

On each of them, an application can today:

- apply the library's schema to its database;
- enqueue coalescing, log and run items in the transaction of its business write, and wake
  the workers after the commit;
- run workers, in a .NET generic host or without one, each with several handlers at once;
- have failed items retried with a backoff, given up as dead items with their reason, and
  requeue a dead item;
- run at most one item of a scope (an optional second key, such as a customer) at a time, in
  a scoped queue;
- keep finished runs for their history, and have finished runs and dead items deleted after
  their retentions;
- collect the metrics of its workers.

The samples in `src/Moltaro.Work.Samples` show these on PostgreSQL, all but the deletion
after retention. For contributors:
[current work](docs/work/README.md).

## What it is, and what it is not

An application keeps its background work in its own database: jobs to run, messages to
deliver, records to recompute. With this library it declares a queue, enqueues items in the
same transaction as the write that creates them, and writes a handler.

The library does the rest:

- **Enqueue in the application's transaction.** An item exists if and only if the business
  write commits. The application joins its ADO.NET `DbTransaction`; an ambient
  `TransactionScope` is not supported.
- **[Three shapes](#the-three-shapes)** of items:
  - coalescing: one item per key, however often it is enqueued;
  - log: every item counts;
  - run: kept with its outcome for its history.
- **Leases and fencing.** Workers claim items in batches under a lease. A holder whose lease
  was reclaimed cannot complete the item.
- **At least once.** A handler may run again for the same item, for example after a lost
  lease, so handlers are written to be idempotent.
- **Retries and dead items.** Failures are retried with a backoff and given up after a limit,
  with the reason kept.
- **Retention.** Every queue cleans up after itself.
- **No polling.** Workers wake through Moltaro.Signals when work is committed, and at the
  earliest due time.

It is not a message broker, a scheduler of cron expressions, a workflow engine or a
dashboard. The [concept](docs/concept.md#7-non-goals-and-possible-later-work) lists all
non-goals.

## The three shapes

Every queue has one of three shapes. All three share leases, retries with a backoff, dead
items and retention. They differ in:

- what an item means;
- what a second enqueue does;
- what remains after success.

### Coalescing: "this object needs attention"

A coalescing queue holds one item per key, and the key names an object of the application.
The item carries no payload: its handler reads the object's current state.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/coalescing-dark.svg">
  <img alt="Coalescing with the key invoice-42: three enqueues while the item waits leave that one item, which runs; two enqueues during the run add one mark, so exactly one more run follows, and then the item is deleted." src="docs/images/coalescing-light.svg">
</picture>

For example, the key `invoice-42` means "recompute the totals of invoice 42".

- **An enqueue while the item waits** adds nothing, and the item's due time becomes the
  earlier of the two. The exception is an item that waits for a retry: it keeps its due
  time, so that its backoff holds.
- **An enqueue while the handler runs** marks the item to run once more after the current
  run, because the handler may have read the state before that change. Any number of
  changes during a run add one mark: one more run, not one per change, and none is lost.
- **After success** the item is deleted, unless it is marked to run once more. So the last
  run reads the latest state.
- **A dead item** is revived by the next enqueue, with its attempts counted from zero. After
  a fix, the next change of the object processes it again.

An enqueue without a delay is due at once, and a worker starts on it right away. To collect
a burst, the application names a delay, for example a second:

- every enqueue within that second finds the item waiting;
- the run starts once, a second after the first enqueue, on the latest state;
- the delay is counted from the database's now, on the database's clock.

### Log: "here is an event, handle each one"

A log queue holds one item per enqueue: every event must be handled, so every event becomes
its own item. For example: "send the confirmation mail of order 17", "notify the webhook of
order 18".

Each item carries a payload that the application serializes. An enqueue always gives one:
`""` for an item without data.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/log-dark.svg">
  <img alt="Log: three enqueues, mail for order 17, webhook for order 18 and mail for order 19, become three items; each waits, runs and is deleted after its run." src="docs/images/log-light.svg">
</picture>

- **After success** the item is deleted.
- **An optional key** keeps a second item out while the first is active. While an item with
  that key waits or runs, an enqueue with the same key adds nothing and reports `KeyActive`.
  Afterwards the key is free, and the same key adds a new item.

  So a business transaction that is retried while its first mail still waits adds no second
  mail. A mail that must go out at most once, ever, needs the application's own unique row,
  written in the same transaction.

### Run: "an operation whose history matters"

A run queue holds, like a log, one item per enqueue, with a payload. The difference is what
remains after success: a run is kept, with its status, attempts, times and last error, for
the queue's finished retention.

So an application can show its history, for example: "import of file X: enqueued 10:00,
2 attempts, finished 10:03".

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/run-dark.svg">
  <img alt="Run with the optional key nightly-import: an enqueue creates an item, which waits and then runs; a second enqueue with the same key while the item is active adds nothing; after success the item is kept with its outcome, completed, enqueued 10:00, finished 10:03, for the queue's finished retention." src="docs/images/run-light.svg">
</picture>

- **An optional key** keeps two runs with that key from being active at once. With the key
  `nightly-import`, an enqueue of a second import adds nothing and reports `KeyActive` while
  one waits or runs. Once that run ends, the key is free again.

### Side by side

| | Coalescing | Log | Run |
| --- | --- | --- | --- |
| **An item means** | An object that needs attention | An event to handle | An operation whose history matters |
| **Payload** | None | Yes | Yes |
| **A second enqueue while the first waits** | Adds nothing | A new item; with a key, nothing | A new item; with a key, nothing |
| **An enqueue while the handler runs** | One more run after this one | A new item; with a key, nothing | A new item; with a key, nothing |
| **After success** | Deleted, unless marked to run once more | Deleted | Kept for the queue's finished retention |

### Which one to choose

- To bring an object to its current state, when the changes in between do not matter:
  **coalescing**.
- When every event must be handled and no history is needed: **log**.
- When someone needs to see what ran and how it ended: **run**.

## Quick start

The code below is sample 04 of `src/Moltaro.Work.Samples`, shortened: an application in a
.NET generic host, here on PostgreSQL.

Declare each queue once, as a static field that the code that enqueues and the worker share:

```csharp
internal static class Queues
{
    // One item per price list, however often its prices change; the handler reads the list's current prices.
    public static readonly WorkQueue PriceLists = new("price-lists", WorkShapeEnum.Coalescing);
}
```

Write the handler of its items. It may run more than once for an item, so it is idempotent.
Besides `Completed` it can return `WorkHandlerResult.Retry(reason)` or
`WorkHandlerResult.GiveUp(reason)`:

```csharp
internal sealed class PriceListHandler : IWorkHandler
{
    public Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Recomputing {item.Key}, attempt {item.Attempt}.");

        return Task.FromResult(WorkHandlerResult.Completed);
    }
}
```

Register the signal host of the process, the store and its client, and a worker. Apply the
schema before the host runs:

```csharp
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

// One worker of the queue, with two handlers at once; each item gets a scope and a handler of its own.
builder.Services.AddWorkWorker<PriceListHandler>(Queues.PriceLists, options => options.Lanes = 2);

using IHost app = builder.Build();

// The schema of Moltaro.Work, applied where it is missing through the container's store, before the start
// runs the worker.
await app.Services.GetRequiredService<IWorkStore>().ApplySchemaAsync(cancellationToken);

await app.StartAsync(cancellationToken);
```

Enqueue in the transaction of the business write, commit it, then wake the workers. The
item exists if and only if the transaction commits:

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

An application joins its transaction once, where it begins it, and passes the
`WorkTransaction` along with the `DbTransaction` to the code that writes. Sample 09 does so
with an EF Core `DbContext` and its execution strategy.

## Deployment

The workers are woken through [Moltaro.Signals](https://github.com/andrton/Moltaro.Signals).
In a deployment:

- one process, usually the one that runs the workers, registers the signal host with
  `AddSignalHost`, at an address and port that the other processes can reach;
- every other process registers `AddSignalClient` to that host, with the same token;
- a process that only enqueues registers `AddWork` and no worker.

Sample 08 runs the two processes in one run. The process that enqueues registers:

```csharp
webBuilder.Services.AddSignalClient(options =>
{
    options.HostEndPoint = hostEndPoint;
    options.Token = token;
});
webBuilder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
webBuilder.Services.AddWork(services => new PostgreSqlWorkStore(services.GetRequiredService<NpgsqlDataSource>()));
```

Without a reachable signal host a wake reaches no worker. The workers still find the items,
but only at their idle bound, `WorkWorkerOptions.IdleBound`, one minute by default.

The metric `moltaro.work.idle_claims` shows it: it counts the items that workers found only
at their idle bound, so a missing wake shows as a rising count. See [Metrics](#metrics).

## Metrics

Each worker reports its queue through `System.Diagnostics.Metrics` of .NET:

- the meter is `Moltaro.Work`, which `WorkMetrics.MeterName` names;
- every measurement carries the tag `moltaro.work.queue` with the queue's name, which a
  Prometheus exporter writes as the label `moltaro_work_queue`.

The library takes no dependency for it: OpenTelemetry collects the meter by its name.
Sample 11 does so with OpenTelemetry's in-memory exporter, where an application adds its own,
such as Prometheus's or OTLP's:

```csharp
using MeterProvider meters = Sdk.CreateMeterProviderBuilder()
    .AddMeter(WorkMetrics.MeterName)
    .AddInMemoryExporter(exported)
    .Build();
```

In a generic host, `AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(WorkMetrics.MeterName))`
of the package `OpenTelemetry.Extensions.Hosting` does the same.

| Instrument | Kind | Name in Prometheus | What it measures |
| --- | --- | --- | --- |
| `moltaro.work.claims` | Counter, `{item}` | `moltaro_work_claims_total` | The items of each claim that took any |
| `moltaro.work.completions` | Counter, `{item}` | `moltaro_work_completions_total` | Each attempt reported as `Completed` |
| `moltaro.work.retries` | Counter, `{item}` | `moltaro_work_retries_total` | Each attempt reported as `Retried` |
| `moltaro.work.dead` | Counter, `{item}` | `moltaro_work_dead_total` | Each attempt reported as `Dead` |
| `moltaro.work.idle_claims` | Counter, `{item}` | `moltaro_work_idle_claims_total` | The items a worker found only at its idle bound |
| `moltaro.work.depth` | Gauge, `{item}` | `moltaro_work_depth` | The queue's waiting items, due or not |
| `moltaro.work.oldest_due_age` | Gauge, `s` | `moltaro_work_oldest_due_age_seconds` | How long the oldest due item has waited, 0 when none is due |

What to know when reading them:

- An item that a signal and the idle bound bring at the same moment counts as an idle claim.
- `oldest_due_age` includes an item behind a held scope. It rises while a long item holds
  its scope, which is serialization, not a backlog.
- The gauges come with the question a worker already asks the database, of when its queue
  next has an item to claim or to delete, so they cost no statement more.
- Each process reports what its workers last found: the workers of one queue in one process
  write one series.
- Under a steady backlog, while every claim fills the worker's free lanes, the gauges are
  refreshed about once per idle bound.

## Performance

Tests assert the exact counts on every database:

- a batch of 10 items costs one statement for its claim, one for its heartbeat and one for
  each completion;
- an idle worker sends one statement per idle bound and none in between.

Times depend on the machine. The program in `src/Moltaro.Work.Measurements` measures them:

| Database | After a due time | After a commit | After a lost lease | A look | Enqueues per second | A scoped claim | A drain |
| --- | --- | --- | --- | --- | --- | --- | --- |
| PostgreSQL | 19.2 ms, at most 37.1 ms | 3.2 ms, at most 3.9 ms | 8.01 s | 25.2 ms | 13,499 and 12,048 | 4.3 ms | 81.5 s and 103.8 s |
| SQL Server | 27.5 ms, at most 104.0 ms | 9.1 ms, at most 14.9 ms | 8.01 s | 15.5 ms | 1,747 and 1,759 | 10.7 ms | 170.5 s and 193.7 s |
| MySQL | 27.1 ms, at most 36.7 ms | 9.8 ms, at most 14.5 ms | 8.02 s | 17.4 ms | 5,372 and 7,431 | 10.7 ms | 227.4 s and 234.4 s |

Measured on 5 December 2026 on an Intel Core i9-13900H with 20 logical processors, Windows
10.0.26300 and .NET 10.0.15, with PostgreSQL 15.20, SQL Server 2019 CU32 (15.0.4510.2) and
MySQL 8.4.13 in Docker on the same machine, through Npgsql 11.0.0, Microsoft.Data.SqlClient
8.0.0 and MySqlConnector 3.0.0.

- **After a due time:** from the due time of an item to the start of its handler in an idle
  worker, the median and the largest of 20. The target is one second.
- **After a commit:** from the commit of an enqueue and its wake to the start of the handler,
  the median and the largest of 20. The target is one wake-up.
- **After a lost lease:** a holder died with a lease of 2 seconds; the time from the end of
  its lease to the start of the handler in an idle worker, at most its idle bound of 10
  seconds.
- **A look:** the question of a worker for its next due time, over 100,000 waiting items, the
  mean of 10.
- **Enqueues per second:** 20 transactions at once, each enqueuing 5,000 new keys, without a
  scope and in 1,000 scopes. On SQL Server concurrent enqueues wait for each other in tempdb,
  as [storage](docs/storage.md#sql-server) says.
- **A scoped claim:** one claim of 20 items from a scoped queue with 100,000 due items in
  1,000 scopes, the median of 10. It reads the due items in the order of their due times
  until it has its batch, so it stays small as the backlog grows. Where many items of one
  scope fall due before those of other scopes, it reads each of them, as
  [storage](docs/storage.md#the-provider-contract) says.
- **A drain:** one worker of 20 lanes, whose handler completes at once, takes 20,000 items
  from a backlog of 100,000, without a scope and in 1,000 scopes.

To measure on another machine, run `dotnet run --project Moltaro.Work.Measurements -c Release`
from `src`, with the variables of [Building](#building).

## Packages

| Package | Contents |
| --- | --- |
| `Moltaro.Work` | The database-neutral core |
| `Moltaro.Work.PostgreSql` | The PostgreSQL provider |
| `Moltaro.Work.SqlServer` | The SQL Server provider |
| `Moltaro.Work.MySql` | The MySQL provider |
| `Moltaro.Work.Hosting` | Registration in a .NET generic host |

Nothing is published yet. The packages will be published on [nuget.org](https://www.nuget.org)
by the [Publish](.github/workflows/publish.yml) workflow when a version tag is pushed.

## Documentation

- [Concept](docs/concept.md): where it comes from, shapes and rules, providers, decisions
  and quality bar.
- [Storage](docs/storage.md): the provider contract and what the schemas of PostgreSQL, SQL
  Server and MySQL mean, with what each database needs.
- Explanations, each also as an HTML page that opens in a browser, the first three animated:
  - [How an item is claimed, leased and fenced](docs/explanations/claim-lease-fence.md)
  - [How a worker wakes without polling](docs/explanations/waking.md)
  - [The three shapes](docs/explanations/shapes.md)
  - [How the library is built](docs/explanations/architecture.md)
- [Documentation index](docs/README.md), [current work](docs/work/README.md), and
  [branches and releases](docs/work/branches.md): how work reaches `main` and how a version
  is released.
- [How the project is built](AGENTS.md): architectural principles, code style and working
  rules, for people and coding agents.

## Building

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). Run the commands
from the `src` directory.

```bash
dotnet build
```

```bash
dotnet test
```

The tests of each provider need its database. An environment variable holds a connection
string to it:

| Variable | Database |
| --- | --- |
| `MOLTARO_WORK_POSTGRESQL` | PostgreSQL 15 or later |
| `MOLTARO_WORK_SQLSERVER` | SQL Server 2019 or later |
| `MOLTARO_WORK_MYSQL` | MySQL 8.4 or later |

The tests use it as a server: they create their databases there and drop them at the end.
Without its variable, the tests of that provider fail.

The samples run with `dotnet run --project Moltaro.Work.Samples`. They use
`MOLTARO_WORK_POSTGRESQL` as a database where they create their tables and leave them.

## License

[Apache License 2.0](LICENSE)
