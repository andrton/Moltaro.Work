# Moltaro.Work

Durable background work for .NET on PostgreSQL, SQL Server and MySQL: enqueue in your own
transaction, coalesce work per key, claim with leases and fencing, retry with backoff and
dead items, clean up by retention, wake at once with
[Moltaro.Signals](https://github.com/andrton/Moltaro.Signals).

## Status

In development. The [concept](docs/concept.md) is agreed. The core package `Moltaro.Work`
exists as its public contract, documented: its types check their arguments and options, the
factories of `WorkHandlerResult` check their reason and return their result,
`WorkClient.Join` and `WorkTransaction.EnqueueAsync` hand a checked enqueue to the provider, and
`WorkTransaction.WakeAsync` sets the signal of each queue that the transaction enqueued into.
`WorkWorker.RunAsync` runs a worker: it checks the database, waits for its queue's signal, the
next due time the database tells it or its idle bound, claims for its free lanes, runs the
handler of each item on a lane of its own, renews the leases until the attempt's timeout, hands
the signal on to the other workers of its queue, and writes each outcome with the claim's fence: a
completion, a retry after the queue's backoff, a give-up that makes the item dead with its reason,
or, at its stop, a release that gives the attempt back. It deletes the expired items of its queue
in batches at the expiries the database tells it, or at most an idle bound later, reports each outcome through `AttemptEnded` and its
own failures through `Failed`, measures its claims, its outcomes and what it finds at each look
through `WorkMetrics`, and stops once its handlers have ended. `WorkClient.RequeueAsync` puts a dead
item back and wakes the workers of its queue. The providers `Moltaro.Work.PostgreSql`,
`Moltaro.Work.SqlServer` and `Moltaro.Work.MySql` each have a schema script of version 1, which
[storage](docs/storage.md) describes.
Each script creates the tables on its database: PostgreSQL 15, SQL Server 2019 or MySQL 8.4, or
later. Each store checks its data source and refuses the transaction of an enqueue on another
database. The PostgreSQL, SQL Server and MySQL stores each apply their schema where it is missing,
check the database, enqueue an item of every shape, with a scope or without one, in the application's
transaction, claim the items of a queue in batches under a lease, at most one item of a scope at
a time in a scoped queue, renew the leases, say when the queue next has an item due, complete,
retry, give up and release an item, each write of a holder fenced, requeue a dead item and delete
expired items in batches. The hosting package `Moltaro.Work.Hosting` registers the store, the client
and a worker per queue in a .NET generic host, with a scope per item and its log lines. So an
application on PostgreSQL, SQL Server or MySQL can apply the schema, enqueue coalescing, log and run
items with its business write, wake the workers after its commit, have a worker handle, retry and give up the items, one of a scope at
a time, and keep its runs, requeue a dead item, have its finished runs and dead items deleted after
their retentions, and collect the metrics of its workers, without a host or in one, as samples 02
to 11 show on PostgreSQL. The first epic, the library up to its
first release, is planned in [current work](docs/work/README.md); its first three stages, which
made the whole library work on PostgreSQL, are done, and so is its fourth, the SQL Server and MySQL
providers, which made it work on SQL Server and MySQL.

## What it is, and what it is not

An application keeps its background work in its own database: jobs to run, messages to
deliver, records to recompute. With this library it declares a queue, enqueues items in the
same transaction as the write that creates them, and writes a handler. The library does the
rest:

- an item exists if and only if the business write commits: the application joins its ADO.NET
  `DbTransaction`, and an ambient `TransactionScope` is not supported;
- items come in [three shapes](#the-three-shapes):
  - coalescing: one item per key, however often it is enqueued;
  - log: every item counts;
  - run: kept with its outcome for its history;
- workers claim items in batches under a lease, and a holder whose lease was reclaimed
  cannot complete the item;
- a handler runs at least once and may run again for the same item, for example after a
  lost lease, so handlers are written to be idempotent;
- failures are retried with a backoff and given up after a limit, with the reason kept;
- every queue cleans up after itself;
- workers wake through Moltaro.Signals when work is committed and at the earliest due
  time, never on a polling interval.

It is not a message broker, a scheduler of cron expressions, a workflow engine or a
dashboard. See the [concept](docs/concept.md#7-non-goals-and-possible-later-work) for the
full list of non-goals.

## The three shapes

Every queue has one of three shapes. All three share one mechanism: retries with a backoff,
dead items, leases and retention. They differ in what an item means, what a second enqueue
does, and what remains after success.

### Coalescing: "this object needs attention"

A coalescing queue holds one item per key, and the key names an object of the application.
The item carries no payload: its handler reads the object's current state.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/coalescing-dark.svg">
  <img alt="Coalescing with the key invoice-42: three enqueues while the item waits leave that one item, which runs; two enqueues during the run add one mark, so exactly one more run follows, and then the item is deleted." src="docs/images/coalescing-light.svg">
</picture>

For example, the key `invoice-42` means "recompute the totals of invoice 42". Changes made
while the item waits leave that one item. Changes made while it runs add one more run, not
one per change. So the changes made during one run cost one more run, however many they
are, and the last run reads the latest state.

An enqueue without a delay is due at once, and a worker starts on it right away. An
application that wants a burst collected names a delay, for example a second: every enqueue
within that second then finds the item waiting, and the run starts once, a second after the
first enqueue, on the latest state. The delay is counted from the database's now, on the
database's clock.

- **An enqueue while the item waits** adds nothing, and the item's due time becomes the
  earlier of the two. The exception is an item that waits for a retry: it keeps its due
  time, so that its backoff holds.
- **An enqueue while the handler runs** marks the item to run once more after the current
  run, because the handler may have read the state before that change. Any number of
  changes during a run add one mark: one more run, not one per change, and none is lost.
- **After success** the item is deleted, unless it is marked to run once more.
- **A dead item** is revived by the next enqueue, with its attempts counted from zero. After
  a fix, the next change of the object processes it again.

### Log: "here is an event, handle each one"

A log queue holds one item per enqueue, with a payload that the application serializes;
an enqueue always gives one, `""` for an item without data. For example: "send the
confirmation mail of order 17", "notify the webhook of order 18". Every event must be
handled, so every event becomes its own item.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/log-dark.svg">
  <img alt="Log: three enqueues, mail for order 17, webhook for order 18 and mail for order 19, become three items; each waits, runs and is deleted after its run." src="docs/images/log-light.svg">
</picture>

- **After success** the item is deleted.
- **An optional key** keeps a second item out while the first is active: while an item with
  that key waits or runs, an enqueue with the same key adds nothing and reports `KeyActive`.
  A business transaction that is retried while its first mail still waits then adds no
  second mail. Afterwards the key is free: once the mail was sent, the same key adds a new
  item. A mail that must go out at most once, ever, needs the application's own unique row,
  written in the same transaction.

### Run: "an operation whose history matters"

A run queue holds, like a log, one item per enqueue, with a payload. The difference is what
remains: after success a run is kept, with its status, attempts, times and last error, for
the queue's finished retention, so that an application can show its history. For example: "import
of file X: enqueued 10:00, 2 attempts, finished 10:03".

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/run-dark.svg">
  <img alt="Run with the optional key nightly-import: an enqueue creates an item, which waits and then runs; a second enqueue with the same key while the item is active adds nothing; after success the item is kept with its outcome, completed, enqueued 10:00, finished 10:03, for the queue's finished retention." src="docs/images/run-light.svg">
</picture>

- **An optional key** keeps two runs with that key from being active at once. With the key
  `nightly-import`, an enqueue of a second import adds nothing and reports `KeyActive` while
  one waits or runs; once that run ends, the key is free again.

### Side by side

| | Coalescing | Log | Run |
| --- | --- | --- | --- |
| **What an item means** | An object that needs attention | An event to handle | An operation whose history matters |
| **Payload** | None; the handler reads the current state | Yes | Yes |
| **A second enqueue while the first waits** | Adds nothing; the due time becomes the earlier of the two, unless it waits for a retry | A new item; with a key, nothing | A new item; with a key, nothing |
| **An enqueue while the handler runs** | One mark: one more run after this one, not one per enqueue | A new item; with a key, nothing | A new item; with a key, nothing |
| **After success** | Deleted, unless marked to run once more | Deleted | Kept with its outcome for the queue's finished retention |

### Which one to choose

- To bring an object to its current state, when the changes in between do not matter:
  **coalescing**.
- When every event must be handled and no history is needed: **log**.
- When someone needs to see what ran and how it ended: **run**.

## Quick start

The code below is taken from sample 04 of `src/Moltaro.Work.Samples`, shortened: an
application in a .NET generic host, here on PostgreSQL. It runs today, as "Status" says.

Declare each queue once, as a static field that the code that enqueues and the worker share:

```csharp
internal static class Queues
{
    // One item per price list, however often its prices change; the handler reads the list's current prices.
    public static readonly WorkQueue PriceLists = new("price-lists", WorkShapeEnum.Coalescing);
}
```

Write the handler of its items. It may run more than once for an item, so it is idempotent;
besides `Completed` it can return `WorkHandlerResult.Retry(reason)` or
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

Register the signal host of the process, the store and its client, and a worker, and apply
the schema before the host runs:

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
item exists if and only if the transaction commits. The application joins its ADO.NET
`DbTransaction`; an ambient `TransactionScope` is not supported:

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
`WorkTransaction` along with the `DbTransaction` to the code that writes; sample 09 does so
with an EF Core `DbContext` and its execution strategy.

## Deployment

The workers are woken through [Moltaro.Signals](https://github.com/andrton/Moltaro.Signals).
One process of a deployment, usually the one that runs the workers, registers the signal
host with `AddSignalHost`, at an address and port that the other processes can reach. Every
other process registers `AddSignalClient` to that host, with the same token; a process that
only enqueues registers `AddWork` and no worker. Sample 08 runs both in one run; the process
that enqueues registers:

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
but only at their idle bound, `WorkWorkerOptions.IdleBound`, one minute by default. The metric
`moltaro.work.idle_claims` shows it: it counts the items that workers found only at their idle
bound, so that a missing wake, or a signal host out of reach, shows as a rising count, as
[Metrics](#metrics) says.

## Metrics

Each worker reports its queue through `System.Diagnostics.Metrics` of .NET, on the meter
`Moltaro.Work`, which `WorkMetrics.MeterName` names; every measurement carries the tag
`moltaro.work.queue` with the queue's name. The library takes no dependency for it: OpenTelemetry
collects the meter by its name. Sample 11 does so with OpenTelemetry's in-memory exporter, where an
application adds its own, such as Prometheus's or OTLP's:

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
| `moltaro.work.idle_claims` | Counter, `{item}` | `moltaro_work_idle_claims_total` | The items a worker found only at its idle bound; a signal that comes while it looks then is not told apart |
| `moltaro.work.depth` | Gauge, `{item}` | `moltaro_work_depth` | The queue's waiting items, due or not |
| `moltaro.work.oldest_due_age` | Gauge, `s` | `moltaro_work_oldest_due_age_seconds` | How long the oldest due item has waited, 0 when none is due; it includes an item behind a held scope, so it rises while a long item holds its scope, which is serialization, not a backlog |

A Prometheus exporter writes the tag as the label `moltaro_work_queue`. The gauges are taken at each
look of a worker, its question of when the queue next has an item to claim or to delete, which costs
no statement more. Each process reports what its workers' last look found: the workers of one queue
in one process write one series. A worker whose claims keep finding more items than its lanes take
looks once its last look is an idle bound old.

## Packages

| Package | Contents |
| --- | --- |
| `Moltaro.Work` | The database-neutral core |
| `Moltaro.Work.PostgreSql` | The PostgreSQL provider |
| `Moltaro.Work.SqlServer` | The SQL Server provider |
| `Moltaro.Work.MySql` | The MySQL provider |
| `Moltaro.Work.Hosting` | Registration in a .NET generic host |

They will be published on [nuget.org](https://www.nuget.org) by the
[Publish](.github/workflows/publish.yml) workflow when a version tag is pushed. Nothing is
published yet. [Branches and releases](docs/work/branches.md) describes how work reaches
`main` and how a version is released.

## Documentation

- [Concept](docs/concept.md): where it comes from, shapes and rules, providers, decisions
  and quality bar.
- [Storage](docs/storage.md): the provider contract and what the schemas of PostgreSQL, SQL
  Server and MySQL mean.
- [Documentation index](docs/README.md) and [current work](docs/work/README.md).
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

The tests of each provider need its database: `MOLTARO_WORK_POSTGRESQL` holds a connection
string to PostgreSQL 15 or later, `MOLTARO_WORK_SQLSERVER` to SQL Server 2019 or later, and
`MOLTARO_WORK_MYSQL` to MySQL 8.4 or later. Each is used as a server where the tests create
their databases and drop them at the end: the tests of PostgreSQL and of SQL Server have one
database per run, which every test shares, and those of MySQL one per test class, whose cases
run one after another. Without its variable, the tests of that provider fail. The samples, run
with `dotnet run --project Moltaro.Work.Samples`, use `MOLTARO_WORK_POSTGRESQL` as a database
where they create their tables and leave them.

## License

[Apache License 2.0](LICENSE)
