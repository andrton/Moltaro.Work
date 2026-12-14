# Moltaro.Work

Durable background work for .NET, kept in your application's own PostgreSQL, SQL Server or
MySQL database. Your code enqueues an item in the same transaction as the business write that
creates it, and workers in your own processes run its handler. There is no broker and no server
to run besides your database.

Without a library, every feature that needs such work builds the same machinery again: claiming
rows, leases, retries, giving up, cleaning up, waking the workers. The copies drift apart, and
the differences are bugs: two workers on one job, a retry without a limit, a table nobody
deletes from, retry state lost on a restart. Moltaro.Work owns that machinery once, the same
way on all three databases, so that a feature declares a queue and writes a handler.

New work starts at once: workers are woken through
[Moltaro.Signals](https://github.com/andrton/Moltaro.Signals), a small wake-up library over
TCP whose host runs in one of your processes.

## Status

Version 1.0.3. See the [changelog](CHANGELOG.md) and [upgrading from 0.5](docs/guide.md#upgrading-from-05).

It runs on .NET 10 with one of three databases:

- PostgreSQL 15 or later;
- SQL Server 2019 or later, or Azure SQL Database;
- MySQL 8.4 or later, not MariaDB.

What each needs is in the guide's [checklists](docs/guide.md#before-you-start). On each
database an application can:

- apply the library's schema to its database, and bring a database of 0.1 up to schema
  version 2;
- enqueue coalescing, log and run items in the transaction of its business write, and wake
  the workers after the commit;
- enqueue many items, of any queues and shapes, in one command;
- wake the workers of a queue without an enqueue, for work that another process committed
  without a wake that reached them, or once its signal client is connected again;
- run workers, in a .NET generic host or without one, each with several handlers at once;
- have a batch handler take up to `BatchSize` items in one call, so that a batch costs one claim
  and one outcome command;
- have a handler write in a transaction that the worker begins for its attempt, under the
  queue's option `HandleInTransaction`;
- have failed items retried with a backoff, given up as dead items with their reason, and
  requeue a dead item;
- have every dead item reported to its handler, at least once, also one given up without
  running its handler, after its worker crashed;
- defer an item that cannot run yet without spending an attempt; the metric
  `moltaro.work.deferrals` counts each deferral;
- run at most one item of a scope, such as a customer, at a time;
- keep finished runs for their history, and have finished runs and dead items deleted after
  their retentions;
- collect the metrics of its workers.

Every provider passes one conformance suite on its real database in CI, on PostgreSQL 15, SQL
Server 2019 and MySQL 8.4, its concurrency cases included, and the decisions the worker makes
in .NET are tested deterministically, without a database.

## What it is, and what it is not

What the library does:

- **Enqueue in the application's transaction.** An item exists if and only if the business
  write commits. The application joins its ADO.NET `DbTransaction`; an ambient
  `TransactionScope` is not supported.
- **[Three shapes](#the-three-shapes)** of items:
  - coalescing: one item per key, however often it is enqueued;
  - log: every item counts;
  - run: kept with its outcome for its history.
- **Leases and fencing.** Workers claim many items at once under a lease. A holder whose lease
  was reclaimed cannot complete the item.
- **At least once.** A handler may run again for the same item, for example after a lost
  lease, so handlers are written to be idempotent. Under the queue's option
  `HandleInTransaction` the handler writes in a transaction that the worker begins for its
  attempt, and its writes in that transaction commit only together with the outcome of its
  attempt.
- **Retries and dead items.** Failures are retried with a backoff and given up after a limit,
  with the reason kept, and every dead item is reported to the handler's `HandleDeadAsync`.
- **Retention.** Every queue cleans up after itself.
- **No polling loop.** After commit, `WakeAsync` signals immediately for work due now and
  schedules a wake for future work. A worker also looks once per
  idle bound, one minute by default, to cover a lost wake.

It is not a message broker, a scheduler of cron expressions, a workflow engine or a
dashboard. The [concept](docs/concept.md#7-non-goals-and-possible-later-work) lists all
non-goals.

## Install

The provider of your database brings the core with it. In a .NET generic host, add the hosting
package and Moltaro.Signals' hosting package as well:

```bash
dotnet add package Moltaro.Work.PostgreSql
dotnet add package Moltaro.Work.Hosting
dotnet add package Moltaro.Signals.Hosting
```

On SQL Server or MySQL, `Moltaro.Work.SqlServer` or `Moltaro.Work.MySql` takes the place of the
first. [Packages](#packages) says what each one holds.

## Quick start

The code below is sample 04 of `src/Moltaro.Work.Samples`, shortened: an application in a
.NET generic host, here on PostgreSQL. Before you start, check your database against the
guide's checklist for [PostgreSQL](docs/guide.md#postgresql),
[SQL Server](docs/guide.md#sql-server) or [MySQL](docs/guide.md#mysql), which also shows how
the store of SQL Server and of MySQL is created.

Declare each queue once, as a static field that the code that enqueues and the worker share.
This one holds one item per price list, however often its prices change, and its handler reads
the list's current prices:

```csharp
internal static class Queues
{
    public static readonly WorkQueue PriceLists = new("price-lists", WorkShapeEnum.Coalescing);
}
```

Write the handler of its items:

- It may run more than once for an item, so it is idempotent.
- Besides `Completed`, it can return `WorkHandlerResult.Retry(reason)`,
  `WorkHandlerResult.GiveUp(reason)` or `WorkHandlerResult.Defer(delay)`.
- Its optional `HandleDeadAsync` is called for each item that becomes dead, with the exceptions
  that [the guide](docs/guide.md#reporting-a-dead-item) names.
- The container creates it for every item, so it takes the application's services in its
  constructor.

This one takes the application's lifetime and stops the application, because the sample ends
there:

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

Register the signal host of the process, the store and its client, and a worker. Apply the
schema before the host runs:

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

Enqueue in the transaction of the business write, commit it, then call `WakeAsync`.
For [delayed work](docs/guide.md#when-a-committed-enqueue-wakes-a-worker) the client
arranges a wake at the earliest due time. The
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

The [guide](docs/guide.md) goes on from here: the options and their defaults, a deployment of
several processes, the log lines and the metrics.

## The three shapes

Every queue has one of three shapes. All three share leases, retries with a backoff, dead
items and retention. They differ in what an item means, what a second enqueue does and what
remains after success. [The three shapes](docs/explanations/shapes.md) explains each in
detail.

### Coalescing: "this object needs attention"

One item per key, and the key names an object of the application: `invoice-42` means
"recompute the totals of invoice 42". The item carries no payload: its handler reads the
object's current state.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/coalescing-dark.svg">
  <img alt="Coalescing with the key invoice-42: three enqueues while the item waits leave that one item, which runs; two enqueues during the run add one mark, so exactly one more run follows, and then the item is deleted." src="docs/images/coalescing-light.svg">
</picture>

### Log: "here is an event, handle each one"

One item per enqueue, because every event must be handled, with a payload that the
application serializes: "send the confirmation mail of order 17", "notify the webhook of
order 18".

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/log-dark.svg">
  <img alt="Log: three enqueues, mail for order 17, webhook for order 18 and mail for order 19, become three items; each waits, runs and is deleted after its run." src="docs/images/log-light.svg">
</picture>

### Run: "an operation whose history matters"

One item per enqueue, like a log, with a payload. After success a run is kept with its
outcome, so that an application can show its history: "import of file X: enqueued 10:00,
2 attempts, finished 10:03".

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/run-dark.svg">
  <img alt="Run with the optional key nightly-import: an enqueue creates an item, which waits and then runs; a second enqueue with the same key while the item is active adds nothing; after success the item is kept with its outcome, completed, enqueued 10:00, finished 10:03, for the queue's finished retention." src="docs/images/run-light.svg">
</picture>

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

## Samples

Each folder of [`src/Moltaro.Work.Samples`](src/Moltaro.Work.Samples) is one sample, read in
order. `dotnet run --project Moltaro.Work.Samples`, from `src`, runs them all on PostgreSQL, as
[Building](#building) says; without a database it runs only 01.

| Folder | What it shows |
| --- | --- |
| [`01-Start`](src/Moltaro.Work.Samples/01-Start) | Declaring queues, one of each shape, and a handler; the refusal of a wrong name, without a database |
| [`02-Enqueue`](src/Moltaro.Work.Samples/02-Enqueue) | Applying the schema; a business write and an enqueue in one transaction, committed before the wake |
| [`03-Worker`](src/Moltaro.Work.Samples/03-Worker) | A worker without a generic host, over a signal host in the same process |
| [`04-GenericHost`](src/Moltaro.Work.Samples/04-GenericHost) | A worker in a generic host: `AddSignalHost`, `AddWork` and `AddWorkWorker`, the schema applied before the start |
| [`05-Retries`](src/Moltaro.Work.Samples/05-Retries) | A retry with a reason, a give-up, a handler that throws until its item is dead, and the requeue of that item |
| [`06-LogsAndRuns`](src/Moltaro.Work.Samples/06-LogsAndRuns) | A log item with its payload; a run enqueued twice with one key, the second reporting `KeyActive`, and kept finished |
| [`07-Scopes`](src/Moltaro.Work.Samples/07-Scopes) | A scoped run queue: one import per customer at a time |
| [`08-Deployment`](src/Moltaro.Work.Samples/08-Deployment) | Two processes: a worker service with the signal host, and a web application with a signal client that enqueues |
| [`09-EfCore`](src/Moltaro.Work.Samples/09-EfCore) | An EF Core `DbContext` with an execution strategy: one `WorkTransaction` per unit of work, passed along, then the commit and the wake |
| [`10-Recurring`](src/Moltaro.Work.Samples/10-Recurring) | Recurring work: a coalescing handler that enqueues its own key with a delay |
| [`11-Metrics`](src/Moltaro.Work.Samples/11-Metrics) | The metrics of a worker, collected with OpenTelemetry |
| [`12-Defer`](src/Moltaro.Work.Samples/12-Defer) | A build deferred while an apply of the same application runs, completed at its first attempt |
| [`13-DeadItems`](src/Moltaro.Work.Samples/13-DeadItems) | Dead exports reported to `HandleDeadAsync`, which marks their run records failed: one given up by its handler, one failed until its attempt limit |
| [`14-HandlerTransaction`](src/Moltaro.Work.Samples/14-HandlerTransaction) | A customer's total written through EF Core in the handler's transaction: rolled back with a failed attempt, committed with the completion of the next |
| [`15-WakeWithoutEnqueue`](src/Moltaro.Work.Samples/15-WakeWithoutEnqueue) | A command-line tool's run whose wake reached no worker, started at once by the application's `WorkClient.WakeAsync` of its queue |
| [`16-BatchHandler`](src/Moltaro.Work.Samples/16-BatchHandler) | A batch handler: five changes of the lines of two orders, committed in one transaction, handled in one call that applies each order's changes together and totals it once, with a result per change |
| [`17-BatchEnqueue`](src/Moltaro.Work.Samples/17-BatchEnqueue) | A batch enqueue: an order's summary and two notices, of two queues of different shapes, written in one command of the application's transaction with a result per request; each queue woken once after the commit |

## Performance

A short isolated item in an already running worker takes **two database requests** after
the wake. One claims it and the other writes its fenced outcome. A batch of 50 also takes
two. The shared tests count the driver's commands and separate transaction requests.
The enqueue, the handler's own work, pool resets, startup, heartbeats, dead reports and
scheduled maintenance are outside this count.

- The claim and outcome carry scheduling information. Neither a short claim nor a lane
  freed by an outcome requires a separate scan for queue depth.
- A claim can feed several single-item handlers. Each writes its own outcome.
- One heartbeat command renews the leases of the worker's active attempts.
- A batch enqueue is one command. On MySQL that command runs seven statements per request.
- An idle worker checks once per idle bound. Retention batches also refresh the gauges.

### Measuring one item

From `src`, run `dotnet run --project Moltaro.Work.Measurements -c Release -- --single`
with the same database variables as the full run below. Each series discards 20 warm-up
items and reports p50, p95 and p99 for 200 items. One worker with one lane completes
one coalescing item at a time. The program measures from the return of the producer's
commit to the handler start and to the observed completion. A separate series measures
the claim and the completion write directly. These series cannot be added together.

For frequent short jobs on PostgreSQL, we recommend [Npgsql automatic preparation](docs/guide.md#prepared-statements-for-postgresql).
Start with `Max Auto Prepare=50;Auto Prepare Min Usages=3` on the worker's data source
and compare latency after the pool warms up.

### Measurements on 0.5.0

The figures below predate the change to two requests. They are a baseline for comparison.
Times depend on the machine. The program in `src/Moltaro.Work.Measurements` measures them:

| | PostgreSQL | SQL Server | MySQL |
| --- | --- | --- | --- |
| From a due time to the handler's start, median | 21.3 ms | 25.6 ms | 28.9 ms |
| From a due time to the handler's start, largest | 42.9 ms | 141.5 ms | 42.1 ms |
| From a commit and its wake to the handler's start, median | 3.6 ms | 11.4 ms | 9.2 ms |
| From a commit and its wake to the handler's start, largest | 5.1 ms | 16.9 ms | 11.4 ms |
| From the lease end of a dead holder to the handler's start | 8.00 s | 8.02 s | 8.01 s |
| A worker's question for its next due time, 100,000 items waiting | 22.7 ms | 13.2 ms | 16.8 ms |
| A worker's question for its next due time, 20,000 dead items kept | 4.2 ms | 4.4 ms | 4.6 ms |
| The same question, of an empty queue, in turn with it | 1.8 ms | 2.7 ms | 3.2 ms |
| Enqueues per second, without a scope | 13,885 | 1,634 | 7,441 |
| Enqueues per second, without a scope, in batch enqueues of 1,000 | 109,784 | 1,980 | 8,776 |
| Enqueues per second, in 1,000 scopes | 12,969 | 1,537 | 7,007 |
| One claim of 20 from a scoped backlog of 100,000 | 5.3 ms | 10.4 ms | 10.9 ms |
| Items per second that one worker drains, without a scope | 231 | 105 | 88 |
| Items per second that one worker drains, in 1,000 scopes | 199 | 95 | 77 |

Measured:

- on 11 December 2026, in one run, with nothing else running on the machine;
- on an Intel Core i9-13900H with 20 logical processors;
- on Windows 10.0.26300 and .NET 10.0.16;
- with PostgreSQL 15.20, SQL Server 2019 CU32-GDR (15.0.4510.2) and MySQL 8.4.13, in Docker on
  the same machine;
- through Npgsql 10.0.0, Microsoft.Data.SqlClient 6.1.1 and MySqlConnector 2.6.1.

What each row measures:

- **From a due time:** an item falls due while a worker is idle; the median and the largest
  of 20. The target is one second.
- **From a commit and its wake:** a transaction commits an enqueue and wakes the workers; the
  median and the largest of 20. The target is one wake-up.
- **From the lease end of a dead holder:** a holder died with a lease of 2 seconds; the time
  from the end of its lease to the start of the handler in an idle worker, at most its idle
  bound of 10 seconds.
- **The question for the next due time:** the statement an idle worker sends once per idle
  bound, over 100,000 waiting items; the mean of 10. Its cost grows with the waiting items, and
  with the dead items up to 10,001, which a worker counts at every look, as the next item says.
- **The question over dead items:** the same statement at a queue that keeps 20,000 dead items,
  given up through the store, and nothing waiting. It ran in turn with as many at an empty queue,
  and the figures are the median of 100 each.

  It counts the dead items up to 10,001, which means more than 10,000, so more of them cost no
  more.

  In 0.5.0, a backlog of waiting items fills a busy worker's lanes, so that it looks about once per idle
  bound. Dead items fill none, so a worker that keeps up with its queue pays this count at every
  look, besides the look at each idle bound:
  - after each attempt or report that frees a lane when its last claim found nothing more;
  - after each claim that took fewer items than it asked for;
  - after each take that took fewer reports than its free lanes;
  - after every batch of a delete pass.
- **Enqueues per second:** 20 transactions at once, each enqueuing 5,000 new keys, without a
  scope and in 1,000 scopes. On SQL Server concurrent enqueues wait for each other in tempdb,
  as [storage](docs/storage.md#sql-server) says.
- **Enqueues per second in batch enqueues:** the same 20 transactions, each enqueuing its 5,000
  keys in five batch enqueues of 1,000 requests. On SQL Server and MySQL that is a little faster
  than single enqueues, 1,980 against 1,634 and 8,776 against 7,441 per second, because the
  command still runs each request's statements: on SQL Server one request at a time in a loop,
  on MySQL seven statements per request.
- **One claim of 20:** from a scoped queue with 100,000 due items in 1,000 scopes; the median
  of 10. It reads the due items in the order of their due times until it has its items, so it
  stays small as the backlog grows. Where many items of one scope fall due before those of
  other scopes, it reads each of them, as
  [storage](docs/storage.md#the-provider-contract) says.
- **Drains:** one worker of 20 lanes, whose handler completes at once, takes 20,000 items from
  a backlog of 100,000. Items per second is 20,000 divided by the seconds the drain took. The
  drains took 86.6 s and 100.5 s on PostgreSQL, 191.3 s and 211.6 s on SQL Server, and 228.2 s
  and 261.0 s on MySQL. A drain by more than one worker is not measured.

To measure on another machine, run `dotnet run --project Moltaro.Work.Measurements -c Release`
from `src`, with the variables of [Building](#building).

### The handler's transaction

These counts and times are for 0.5.0. In the current code the claim and the standalone outcome each use one request. The handler still needs a transaction for its application update.

What finishing a short item costs, with `HandleInTransaction` off and on: a coalescing queue
whose handler updates one row of an application table, 5,000 items drained by one worker of 20
lanes. Off, the handler opens a connection and a transaction of its own; on, it writes in the
worker's. Counted on the client, per item; the round trips follow from the counts:

| | Connections | Begins | Commits | Statements | Round trips | Items per second |
| --- | --- | --- | --- | --- | --- | --- |
| PostgreSQL, off | 3.00 | 3.00 | 3.00 | 3.00 | 6.00 | 104 |
| PostgreSQL, on | 2.00 | 2.00 | 2.00 | 3.00 | 5.00 | 233 |
| SQL Server, off | 3.00 | 3.00 | 3.00 | 3.00 | 9.00 | 116 |
| SQL Server, on | 2.00 | 2.00 | 2.00 | 3.00 | 7.00 | 112 |
| MySQL, off | 3.00 | 3.00 | 3.00 | 3.00 | 12.01 | 73 |
| MySQL, on | 2.00 | 2.00 | 2.00 | 3.00 | 9.01 | 78 |

- **Connections, begins and commits** are those of the claim, of the handler's own transaction
  and of the completion. With the option on, the last two are one: the attempt's transaction.
- **Statements** are the commands sent, BEGIN and COMMIT counting as none: the claim, the
  handler's update and the completion. The worker claims for each lane that an attempt frees,
  so each item here has a claim of its own.
- **Round trips** follow from the counts by each driver's rule. A command is one round trip,
  however many statements it holds, and so is a commit. With the option off:
  - Npgsql sends a BEGIN with the next command, so PostgreSQL costs 3 + 3 = 6.
  - Microsoft.Data.SqlClient sends a begin as a request of its own, so SQL Server costs
    3 + 3 + 3 = 9.
  - MySqlConnector sends a begin as a request of its own too. It also resets each connection it
    takes from the pool with a request of its own before it hands it out, so MySQL costs
    3 + 3 + 3 + 3 = 12. Npgsql and SqlClient send that reset with the connection's next request.

  The hundredths are the worker's few other operations.
- **Items per second** is 5,000 divided by the seconds the drain took, in the run named above.
  A drain's rate varies from run to run, so the counts, not the rates, show what the option
  saves: per item a connection, a begin and a commit, and one round trip on PostgreSQL, two on
  SQL Server and three on MySQL.

### Batch handlers

The table below is the 0.5.0 baseline. Current batches use two requests, about 0.04 per item in full batches of 50, before pool resets.

What a batch handler saves: a coalescing queue with a backlog of 10,000 items, drained by one
worker of 20 lanes whose batch handler returns `Completed` for every item and does nothing else,
at `BatchSize` 1, 10 and 50. Counted on the client, per item, as above:

| | Statements | Commits | Round trips | Items per second |
| --- | --- | --- | --- | --- |
| PostgreSQL, `BatchSize` 1 | 2.001 | 2.001 | 4.002 | 180 |
| PostgreSQL, `BatchSize` 10 | 0.201 | 0.200 | 0.401 | 1,777 |
| PostgreSQL, `BatchSize` 50 | 0.041 | 0.040 | 0.081 | 9,073 |
| SQL Server, `BatchSize` 1 | 2.001 | 2.001 | 6.004 | 105 |
| SQL Server, `BatchSize` 10 | 0.200 | 0.200 | 0.601 | 1,031 |
| SQL Server, `BatchSize` 50 | 0.040 | 0.040 | 0.121 | 4,151 |
| MySQL, `BatchSize` 1 | 2.002 | 2.002 | 8.007 | 78 |
| MySQL, `BatchSize` 10 | 0.201 | 0.200 | 0.801 | 885 |
| MySQL, `BatchSize` 50 | 0.040 | 0.040 | 0.161 | 3,438 |

One row is one drain, in the run named above. Each batch costs a claim and an outcome command,
each in a connection and a transaction of the store's own. So the statements, begins, commits
and connections per item fall as `BatchSize` grows.

The round trips follow from those counts by the drivers' rules above. At `BatchSize` 1 that is
2 statements and 2 commits per item, so 4 round trips on PostgreSQL, 6 on SQL Server with its 2
begins, and 8 on MySQL with its 2 begins and 2 connection resets. The thousandths are the
worker's few other operations.

Items per second is 10,000 divided by the seconds the drain took.

## Limitations

- At least once, never exactly once: handlers are written to be idempotent. Under
  `HandleInTransaction` a handler's effects outside its transaction may still happen more than
  once, and the transaction is open as long as the handler runs, so the option is for short
  items.
- An application joins its ADO.NET `DbTransaction`; an ambient `TransactionScope` is not
  supported.
- A scope serializes its items but does not order them; there is no ordering across scopes
  and no priority.
- There is no read API: an application reads the tables with its own SQL.
- Without a reachable signal host, or without `WorkTransaction.WakeAsync` after a commit, new
  work starts at the workers' idle bound, unless a process that reaches the host wakes its
  queue with `WorkClient.WakeAsync`.
- A schema is brought up, never down: after the upgrade to schema version 2, a rollback goes to
  0.2 or later. See [Upgrading from 0.1](docs/guide.md#upgrading-from-01).

The [guide](docs/guide.md#limitations) lists every limitation, each with where it is
explained. How the library differs from other tools is in
[concept §8](docs/concept.md#8-existing-tools).

## Packages

| Package | Contents |
| --- | --- |
| [`Moltaro.Work`](https://www.nuget.org/packages/Moltaro.Work) | The database-neutral core |
| [`Moltaro.Work.PostgreSql`](https://www.nuget.org/packages/Moltaro.Work.PostgreSql) | The PostgreSQL provider |
| [`Moltaro.Work.SqlServer`](https://www.nuget.org/packages/Moltaro.Work.SqlServer) | The SQL Server provider |
| [`Moltaro.Work.MySql`](https://www.nuget.org/packages/Moltaro.Work.MySql) | The MySQL provider |
| [`Moltaro.Work.Hosting`](https://www.nuget.org/packages/Moltaro.Work.Hosting) | Registration in a .NET generic host |

A provider brings the core, and the core brings Moltaro.Signals.

- **In a .NET generic host,** a process adds `Moltaro.Work.Hosting` and
  `Moltaro.Signals.Hosting`, whose `AddSignalHost` or `AddSignalClient` registers the
  signals that wake the workers.
- **Without a generic host,** the provider is enough: the application creates a `SignalHost`
  or a `SignalClient` of Moltaro.Signals, its `WorkClient` and its workers itself, as sample
  03 shows.

## Documentation

- [Guide](docs/guide.md): the options and their defaults, handlers, deployment, log lines,
  metrics, a checklist per database and every limitation.
- [Concept](docs/concept.md): where it comes from, shapes and rules, providers, decisions,
  non-goals and quality bar.
- [Storage](docs/storage.md): the provider contract and what the schemas of PostgreSQL, SQL
  Server and MySQL mean, with what each database needs.
- Explanations, each in Markdown and as a page that GitHub Pages serves, the first five
  animated:
  - The three shapes: [Markdown](docs/explanations/shapes.md),
    [page](https://andrton.github.io/Moltaro.Work/explanations/shapes.html)
  - How an item is claimed, leased and fenced:
    [Markdown](docs/explanations/claim-lease-fence.md),
    [page](https://andrton.github.io/Moltaro.Work/explanations/claim-lease-fence.html)
  - How a worker wakes without polling: [Markdown](docs/explanations/waking.md),
    [page](https://andrton.github.io/Moltaro.Work/explanations/waking.html)
  - How a handler's writes commit with its item:
    [Markdown](docs/explanations/handler-transaction.md),
    [page](https://andrton.github.io/Moltaro.Work/explanations/handler-transaction.html)
  - How a worker runs a batch: [Markdown](docs/explanations/batches.md),
    [page](https://andrton.github.io/Moltaro.Work/explanations/batches.html)
  - How the library is built: [Markdown](docs/explanations/architecture.md),
    [page](https://andrton.github.io/Moltaro.Work/explanations/architecture.html)
- [Documentation index](docs/README.md): the documents in the order to read them.
- [Contributing: how the project is built and reviewed](AGENTS.md).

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
