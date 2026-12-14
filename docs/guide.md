# Guide

For a developer who uses Moltaro.Work: what each database needs, the options of queues and
workers with their defaults, enqueueing one item or a batch, the rules of a handler, a deployment
of several processes, the log lines, the metrics and every limitation. [README.md](../README.md)
introduces the library and its quick start; [storage](storage.md) and the [concept](concept.md)
hold the details this guide links.

## Before you start

Check the database once, before the first worker runs. A worker's first statement is the check
of its store, `CheckDatabaseAsync`: when the schema's version or a setting that the provider
needs does not fit, the worker's run ends with an `InvalidOperationException` that names what it
found. A database error in that check, such as a server out of reach, does not end the run: the
worker reports it through `Failed` and tries again after its `FailureDelay`.

The tables are created in the connection's default schema, by `ApplySchemaAsync` of the store
where they are missing or older, or by the application with the provider's scripts and its own
migration tool. The application owns the driver's data source that the store is created over, and
disposes it.

Under `HandleInTransaction`, the driver's pool holds at least `Lanes` + 1 connections for each
worker of such a queue in the process, besides the application's own. Such a worker holds a
connection of that data source for each attempt that runs, as
[The handler's transaction](#the-handlers-transaction) says, besides the one its loop uses. With
fewer, a heartbeat that waits for a connection past the leases' end loses the worker's items.

The packages need .NET 10 and the Microsoft.Extensions abstractions 10.0 or later, and fit
beside EF Core 10 and its providers. In a generic host, Moltaro.Signals.Hosting 0.1.0 needs
Microsoft.Extensions.Hosting.Abstractions 10.0.15 or later. Each provider needs its driver at
the version below or later; its tests run on that version:

| Database | Driver |
| --- | --- |
| PostgreSQL | Npgsql 10.0.0 |
| SQL Server | Microsoft.Data.SqlClient 6.1.1, with System.Security.Cryptography.Pkcs 10.0.13 |
| MySQL | MySqlConnector 2.6.1 |

### PostgreSQL

- **Version.** PostgreSQL 15 or later.
- **Database.** Its encoding is UTF8; the worker's check refuses another.
- **Rights.** Besides its rights on the tables, the role that enqueues needs USAGE on the
  sequence of `id` of `moltaro_work_item`. Applying the schema needs the right to create
  tables.
- **Schema.** `ApplySchemaAsync` applies it in one transaction, in the first schema of the
  connection's `search_path`, and brings a schema of version 1 up. A role without the right to
  create tables applies [version 1](../src/Moltaro.Work.PostgreSql/Schema/version-1.sql) and
  [version 2](../src/Moltaro.Work.PostgreSql/Schema/version-2.sql), which
  `PostgreSqlWorkStore.GetSchemaScript(1)` and `(2)` return, in that order (on a database of
  0.1, version 2 alone), with its own migration tool.
- **Store.** A `PostgreSqlWorkStore` over an `NpgsqlDataSource`. In a generic host, as sample
  04 registers it:

```csharp
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddWork(services => new PostgreSqlWorkStore(services.GetRequiredService<NpgsqlDataSource>()));
```

#### Prepared statements for PostgreSQL

For workers that repeatedly claim and complete short items, we recommend enabling
[Npgsql automatic preparation](https://www.npgsql.org/doc/prepare.html). It lets
PostgreSQL reuse prepared statements across calls on the same physical connection.
Npgsql disables automatic preparation by default. Updating Moltaro.Work alone does
not enable it.

Start with these settings in the connection string used to create the worker's
`NpgsqlDataSource`. Separate them from existing settings with a semicolon.

```text
Max Auto Prepare=50;Auto Prepare Min Usages=3
```

Each physical connection can keep up to 50 automatically prepared statements.
The preparation threshold is three uses on that connection. Keep the data source
long-lived and leave connection reset enabled. No schema change or manual call to
`PrepareAsync` is needed.

The settings apply to every command on that data source. Compare warmed-up runs
with the same pool size, queue depths and key distribution. Measure median and p95
latency for both worker completions and application queries sharing the pool. To
turn automatic preparation off, set `Max Auto Prepare=0` and recreate the data source.

The details are in [storage, PostgreSQL](storage.md#postgresql).

### SQL Server

- **Version.** SQL Server 2019 or later, or Azure SQL Database.
- **Database.** READ_COMMITTED_SNAPSHOT is ON; the worker's check refuses a database without
  it.
- **Sessions.** Every session that changes the tables, the application's included, has the SET
  options of filtered indexes: ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT,
  CONCAT_NULL_YIELDS_NULL and QUOTED_IDENTIFIER ON, and NUMERIC_ROUNDABORT OFF. The defaults
  of Microsoft.Data.SqlClient meet them at a compatibility level of 90 or higher.
- **Rights.** Rights on the tables. Applying the schema needs the right to create tables.
- **Schema.** `ApplySchemaAsync` applies it in one transaction and brings a schema of version 1
  up. A user without the right to create tables applies
  [version 1](../src/Moltaro.Work.SqlServer/Schema/version-1.sql) and
  [version 2](../src/Moltaro.Work.SqlServer/Schema/version-2.sql), which
  `SqlServerWorkStore.GetSchemaScript(1)` and `(2)` return, each one batch without `GO`, in that
  order (on a database of 0.1, version 2 alone), with its own migration tool.
- **Store.** A `SqlServerWorkStore` over a data source of Microsoft.Data.SqlClient; its
  constructor opens no connection. In a generic host, the application registers the
  `DbDataSource` that `SqlClientFactory.Instance.CreateDataSource(connectionString)` returns as
  a singleton, and `AddWork` creates the store over it, as on PostgreSQL. The store over its
  data source:

```csharp
await using DbDataSource dataSource = SqlClientFactory.Instance.CreateDataSource(connectionString);

_ = new SqlServerWorkStore(dataSource);
```

The details are in [storage, SQL Server](storage.md#sql-server).

### MySQL

- **Version.** MySQL 8.4 or later, with InnoDB tables. MariaDB is not supported.
- **Binary logging.** Where binary logging is on, it is row-based, because reads that skip locked
  rows are unsafe for statement-based replication. The worker's check refuses another
  `binlog_format`.
- **Packet size.** The server's `max_allowed_packet` bounds one command. MySQL's default is 64 MB.
  - *The outcome command of a batch handler* takes about 28 KB per item at most, when each of a
    reason's 4,000 characters is escaped. That is 28 MB for a batch of 1,000, within the default.
    A command larger than `max_allowed_packet` fails, and the items of its batch run again after
    their leases. Where a server sets it lower, raise it, or choose a smaller `BatchSize`.
  - *A batch enqueue* sends about 1.7 KB per request, plus its texts. They are counted as
    [storage](storage.md#mysql) counts them. Each `"`, `&`, `'`, `+`, `<`, `>`, `` ` ``,
    backslash, control character and character outside ASCII takes up to 7 bytes, and one outside
    the Basic Multilingual Plane 14. Any other character of ASCII takes a byte. A call larger
    than `max_allowed_packet` fails, and MySqlConnector closes the connection. So the caller's
    rollback is refused with `InvalidOperationException`, and nothing stays behind. The caller
    splits its list.
- **Sessions.** Two settings of a session:
  - `sql_mode` must not hold `NO_BACKSLASH_ESCAPES`, on the store's connections or on a caller's
    connection that enqueues. With it, a single enqueue or a single write of a reason stores each
    backslash of a text twice. A batch enqueue or the outcomes of a batch store each character
    that their JSON escapes as the escape sequence.
  - `sql_safe_updates` must be off on the store's connections, as the server's default has it.
    With it on, the store's operations fail with error 1175. A caller's connection that only
    enqueues may have it on.
- **Rights.** Besides its rights on the tables, the database user needs CREATE TEMPORARY TABLES.
  Without it the store's operations fail with error 1044. Applying the schema needs the right to
  create tables.
  - For a batch enqueue, the database user through which the application enqueues needs CREATE
    TEMPORARY TABLES too, where it is not the store's user. Without it a batch enqueue fails with
    1044. A single enqueue does not need it.
- **Schema.** `ApplySchemaAsync` applies it in the connection's database and brings a schema of
  version 1 up. MySQL commits every `CREATE TABLE` at once, so a run that fails halfway leaves
  tables behind, and the next `ApplySchemaAsync` completes them. A user without the right to
  create tables applies [version 1](../src/Moltaro.Work.MySql/Schema/version-1.sql) and
  [version 2](../src/Moltaro.Work.MySql/Schema/version-2.sql), which
  `MySqlWorkStore.GetSchemaScript(1)` and `(2)` return, in that order (on a database of 0.1,
  version 2 alone), with its own migration tool.
- **Store.** A `MySqlWorkStore` over a `MySqlDataSource` of MySqlConnector; its constructor
  opens no connection. In a generic host, the application registers its `MySqlDataSource` as a
  singleton, and `AddWork` creates the store over it, as on PostgreSQL. The store over its data
  source:

```csharp
await using var dataSource = new MySqlDataSource(connectionString);

_ = new MySqlWorkStore(dataSource);
```

The details are in [storage, MySQL](storage.md#mysql).

## Queues

A queue is declared once, as a static field that the code that enqueues and the worker share,
with its name, its shape and its options:

```csharp
public static readonly WorkQueue MailOut = new(
    "mail-out",
    WorkShapeEnum.Log,
    new WorkQueueOptions { AttemptLimit = 5, RetryDelay = TimeSpan.FromSeconds(30) });
```

| Option of `WorkQueueOptions` | Default | Range | What it sets |
| --- | --- | --- | --- |
| `AttemptLimit` | 10 | 1 to 1000 | The most attempts of an item before it is dead. An attempt is one claim, so a lease that ends without a completion counts as one; a defer gives its claim back, so it never counts |
| `RetryDelay` | 10 seconds | Above zero, at most 3650 days | The delay after the first failed attempt; it doubles after each further one, up to `MaxRetryDelay` |
| `MaxRetryDelay` | 1 hour | At least `RetryDelay`, at most 3650 days | The longest delay before a retry |
| `FinishedRetention` | 7 days | Above zero, at most 3650 days | How long a finished run is kept before it is deleted. Only a run is ever finished |
| `DeadRetention` | 30 days | Above zero, at most 3650 days | How long a dead item is kept before it is deleted; until then the application can read it and requeue it |
| `Scoped` | `false` | `true` or `false` | Whether the items may carry a scope, a second key of which at most one item is held at a time |
| `HandleInTransaction` | `false` | `true` or `false` | Whether the worker runs the handler in a transaction that it begins for each attempt on the store's database, and writes the attempt's outcome in it before it commits it, as [The handler's transaction](#the-handlers-transaction) says |

The constructor of `WorkQueue` validates the options and copies them. A value outside its range
gives `ArgumentOutOfRangeException`, and `MaxRetryDelay` below `RetryDelay` gives
`ArgumentException`, each with the name of the option.

- **A name** is 1 to 100 characters, each one of `A–Z a–z 0–9 _ -`, and compares exactly, case
  included.
- **A name means one queue.** Every process that uses it declares it with the same shape and
  options; the library cannot check that across processes.

## Enqueueing

An application enqueues in the transaction of its business write, as the
[quick start](../README.md#quick-start) shows:
1. `WorkClient.Join` joins its `DbTransaction`.
2. `EnqueueAsync` of the `WorkTransaction` writes on the transaction's connection.
3. Call `WorkTransaction.WakeAsync` after commit, including for delayed work.

An item exists if and only if the transaction commits.

### When a committed enqueue wakes a worker

A missing or zero delay signals the queue immediately. A queue with only future work
gets no signal at commit. For example, an item delayed by 30 minutes causes no immediate
claim. If the delay has elapsed by the time you call `WakeAsync`, the signal goes out now.
An existing key can keep an earlier due time. The built-in stores report that time with
the enqueue so a commit that unlocks an already due item can wake a worker immediately.

Keep one long-lived `WorkClient` per application. It schedules at most one wake per queue,
at the earliest deadline, and returns without waiting for it. A worker on the same client
can learn the deadline from a claim or an idle check and retire that wake. A separate
producer can still signal a worker in another process at the deadline. The database
decides when a worker may take the item.

Workers still check at `IdleBound` (one minute by default). This covers a producer that
exits before sending a delayed signal, as well as a lost signal. If the delay exceeds
the longest possible idle bound, workers will check before it expires. An explicit
`WorkClient.WakeAsync(queue)` always signals immediately.

### A batch enqueue

`EnqueueAsync` of a list of `WorkEnqueueRequest` writes many items in one command, into any mix
of queues and shapes. Each request has the arguments of a single enqueue. Sample 17 enqueues the
summary of an order and two notices with one change of the order:

```csharp
IReadOnlyList<WorkEnqueueResult> results = await work.EnqueueAsync(
    [
        new WorkEnqueueRequest(Queues.OrderSummaries, Key: "order-17"),
        new WorkEnqueueRequest(Queues.OrderNotices, Payload: """{"order":17,"to":"customer"}"""),
        new WorkEnqueueRequest(Queues.OrderNotices, Payload: """{"order":17,"to":"warehouse"}"""),
    ],
    cancellationToken);
```

**When to use one.** When one change of an application needs many items, such as one for each
consumer of the change. The call sends one command in the caller's transaction instead of one per
request, with the effects and results of the single enqueues.

On MySQL that command still runs seven statements per request. It passes the requests through a
temporary table, for which the user needs the right CREATE TEMPORARY TABLES.

On SQL Server that command enqueues the requests one at a time, in a loop inside the command. It
saves the round trips of single enqueues, not their statements.

[README's Performance](../README.md#performance) shows the enqueues per second of batch enqueues of
1,000 requests on each database, beside single enqueues.

What a batch enqueue gives up is the order of the ids. The ids of new items, and so the order in
which workers claim them, need not follow the request order.

- **Results.** One `WorkEnqueueResult` per request, in the order of the requests. Each is the
  result that its single enqueue would give if the requests were enqueued one after another in
  that order:
  - A later request of a coalescing key enqueues into the item that an earlier one added or
    found: `Coalesced`.
  - A later request of a log or run key gives `KeyActive`, and its payload is dropped.
  - An item keeps the scope of the request that added it.
  - A dead coalescing item is revived, `Added`, as a single enqueue revives it.
- **Order.** The effects follow the request order. The provider writes the rows it may lock in
  the order of their queues and keys. So two batch enqueues of shared keys never wait for each
  other in a cycle, and neither do a batch enqueue and the outcome command of a batch handler. Two
  cases can end in a deadlock:
  - On MySQL at REPEATABLE READ or SERIALIZABLE, the gap locks that [storage](storage.md#mysql)
    describes can still end one of them as a deadlock victim (1213), which the caller retries.
  - A transaction that enqueues shared keys in another order, such as single enqueues out of key
    order, can deadlock with either, as with another transaction's single enqueues.
- **Limits.**
  - At most 1,000 requests. A caller splits a longer list into calls of the same transaction.
    Each call locks its keys in key order only among its own requests. So two transactions that
    split shared keys over several calls can deadlock, unless each sorts its whole list before it
    splits it. The caller retries a deadlock.
  - A caller that splits a list sorts it first, stably: by queue name and then by key, in key
    order as [Lock order](#lock-order) defines it. That is `StringComparer.Ordinal`, except that
    on PostgreSQL and MySQL a key with a character outside the Basic Multilingual Plane sorts by
    code point. Requests of one key then keep their request order, which decides their effects.
  - An empty list sends nothing and returns an empty list.
  - On MySQL the server's `max_allowed_packet` bounds the size of one call, and the database user
    of the caller's connection needs CREATE TEMPORARY TABLES, as the [checklist](#mysql) says.
- **Checks.** Every request is checked as a single enqueue checks its arguments, before anything
  is written. An invalid request is refused by the call, with the `ParamName` `requests` and a
  message that names its index. Nothing is written, and the transaction stays open.
- **Errors.** A database error reaches the caller through the task, as the driver's
  `DbException`, as for a single enqueue. The transaction is then as its database leaves it:
  - rolled back;
  - aborted;
  - or with the failed statement alone undone, which SQL Server and MySQL do for some errors. The
    call's other writes then stand until the caller rolls back.

  After a failed or cancelled call the transaction takes no more enqueues. The caller rolls it
  back and retries it, as for any write. On MySQL, a call larger than `max_allowed_packet` loses
  the connection, so the caller's rollback then throws `InvalidOperationException`: the
  transaction has ended with the connection.
- **The wake.** `WakeAsync` after the commit uses the earliest wake per queue across all calls in
  the transaction. One immediate request is enough to signal that queue now.

[A batch enqueue, step by step](explanations/batches.md#a-batch-enqueue) follows a call in the
frame of sample 17 from its checks to the wake.

## Workers

A worker runs the handler of one queue. In a generic host, `AddWorkWorker` registers it with
its options, as sample 04 does:

```csharp
builder.Services.AddWorkWorker<PriceListHandler>(Queues.PriceLists, options => options.Lanes = 2);
```

A container takes one worker per queue: `AddWorkWorker` and `AddWorkBatchWorker` refuse a second
worker of the same queue name, of either kind, with an `ArgumentException`.

Without a generic host, the application creates a `WorkWorker` over its `WorkClient` and runs
it, as sample 03 does.

| Option of `WorkWorkerOptions` | Default | Range | What it sets |
| --- | --- | --- | --- |
| `Lanes` | 1 | 1 to 1000 | The calls of the handler that run at once, each on a lane: an attempt of an item, or for a batch handler one call with a batch (one attempt of each of its items), and reports of dead items. A claim asks for the free lanes times `BatchSize` items, and a take for as many reports as there are free lanes |
| `BatchSize` | 1 | 1 to 1000, and `Lanes` × `BatchSize` at most 1000 | The most items one call of a batch handler gets, as [Batch handlers](#batch-handlers) says. A worker on `IWorkHandler` runs one item per call and takes only 1 |
| `LeaseDuration` | 30 seconds | Above zero, at most the longest timer | The lease that each claim and each heartbeat sets, by the database's clock; also the lease of a report of a dead item, after which another worker may take it |
| `HeartbeatInterval` | 10 seconds | Above zero, at most half of `LeaseDuration` | How often the worker renews the leases of the items it holds |
| `AttemptTimeout` | 1 hour | Above zero, at most the longest timer | The longest one attempt runs before the worker cancels its handler's token and renews its lease no more; for a batch handler it bounds the whole call |
| `IdleBound` | 1 minute | Above zero, at most the longest timer | The longest the worker waits while nothing it knows is due; it alone limits how long an item waits whose wake was lost |
| `FailureDelay` | 5 seconds | Above zero, at most the longest timer | How long the worker waits after one of its statements failed, before it tries again |
| `RetentionBatchSize` | 1000 | 1 to 100000 | The most items one delete of expired items removes |

The longest timer is that of `TimeProvider`, `TimeSpan.FromMilliseconds(uint.MaxValue - 1)`,
about 49.7 days.

The constructor of `WorkWorker` validates the options and copies them. A value outside its range
gives `ArgumentOutOfRangeException`. It refuses with `ArgumentException`:
- a `HeartbeatInterval` above half of `LeaseDuration`;
- `Lanes` × `BatchSize` above 1000, because one heartbeat renews the leases of every item a worker
  holds;
- a `BatchSize` from 2 to 1000 for a worker on `IWorkHandler`.

In a generic host such a value fails the start of the application.

## Handlers

A handler implements `IWorkHandler` for the items of one queue: `HandleAsync` runs each attempt,
and the optional `HandleDeadAsync` is told of each item that becomes dead, as
[Reporting a dead item](#reporting-a-dead-item) says. A batch handler, `IWorkBatchHandler`, gets
many items in one call and returns a result for each, as [Batch handlers](#batch-handlers) says;
the rules below hold for each of its items.

- **It may run more than once for an item,** for example when the lease of its attempt was lost
  after its effect, so it is written to be idempotent. The library never lets two holders
  complete the same item, but it does not make the handler's effects exactly-once. In a queue
  whose `HandleInTransaction` is on, its writes in the attempt's transaction commit only together
  with the outcome of its attempt, as [The handler's transaction](#the-handlers-transaction) says.
- **It returns the outcome of its attempt.** The worker writes the outcome, and the handler writes
  nothing of the item. The outcome is one of these:
  - `WorkHandlerResult.Completed`.
  - `WorkHandlerResult.Retry`, with a reason or without one. It counts the attempt as a failure
    does: the item is due again after the queue's backoff, or dead at the attempt limit.
  - `WorkHandlerResult.GiveUp` with a reason, when the item cannot succeed, so that it is dead at
    once.
  - `WorkHandlerResult.Defer` with a delay, when the item cannot run yet, as
    [Deferring an item](#deferring-an-item) says.
- **An exception it throws is a failure,** and so is a `null` result: the item is retried after
  the backoff and is dead at the attempt limit. The reason kept with a failed attempt is the
  exception's `ToString()`, cut to at most 4000 characters.
- **Its token is cancelled** when the worker's stop begins, at the attempt timeout, and when the
  lease of the attempt is lost. A batch handler's token is cancelled when the lease of any item of
  its batch is lost. After a stop began, an attempt that ends with anything but `Completed` or
  `Defer` is released: the item is waiting again at once, with the attempts it had before.
- **It may be called from several threads at once,** one call per lane: an item, or a batch for a
  batch handler. In a generic host each item, or each batch, gets a service scope and a handler of
  its own.

Sample 05 gives an item up and asks for a retry:

```csharp
if (item.Key == "invoice-43")
{
    Console.WriteLine($"Exporting {item.Key}: the invoice was deleted, so the handler gives the item up.");

    return Task.FromResult(WorkHandlerResult.GiveUp("Invoice 43 was deleted: there is nothing to export."));
}

if (item.Attempt == 1)
{
    Console.WriteLine($"Exporting {item.Key}, attempt 1: the target is busy, so the handler asks for a retry.");

    return Task.FromResult(WorkHandlerResult.Retry("The export target is busy."));
}
```

A dead item stays until its dead retention ends. `WorkClient.RequeueAsync` puts it back, with
its attempts counted from zero, as sample 05 does once the cause is fixed.

### Reporting a dead item

`HandleDeadAsync` of the handler is called for every item of its queue that becomes dead, with the
item and the reason it was given up with. An item becomes dead in one of three ways:
- given up by the handler;
- failed at the attempt limit;
- dead without the handler, at a claim beyond the attempt limit after the lease of its last attempt
  was lost, as when its worker crashed.

The item is as its last claim took it. So in that last case its `Attempt` is the attempt limit plus
one, and the handler did not run for it.

It is where an application records that work failed for good, or raises an alert. A query of the
dead items finds them only while dead retention keeps them, and has to be repeated and to remember
what it found. The report tells the application when the item dies.

The member has a default, which does nothing, so that the report completes. So a worker completes
each report it takes, and tells the application nothing, when its handler:
- lacks the member, such as a process of the previous build during a rollout;
- or has a method that does not implement the member, because it is misnamed, not public or takes
  other parameters. The compiler does not report that.

Sample 13 keeps a run record of each export in the application's table, written in the
transaction that enqueues the export, running until the handler completes the export. Its
`HandleDeadAsync`, shortened, makes the record of a dead export failed, with the reason:

```csharp
public async Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken)
{
    await using NpgsqlCommand fail = dataSource.CreateCommand(
        "UPDATE sample_run SET state = 'failed', reason = @reason WHERE item_id = @item_id");
    fail.Parameters.AddWithValue("reason", reason);
    fail.Parameters.AddWithValue("item_id", item.Id);

    await fail.ExecuteNonQueryAsync(cancellationToken);
}
```

`HandleAsync` cannot do that for every dead item. When the worker of the last attempt crashes, or
its lease is lost, the item is dead at the next claim, without its handler, and only its report
tells the application. So no record stays running, as long as its report succeeds before dead
retention.

Write it idempotent and short, well within `LeaseDuration`, 30 seconds by default, which no
heartbeat renews. Pass its token on: a call cut off at its token is a failure and comes again.

- **At least once.** The give-up that makes the item dead writes its pending report in the same
  statement, and the report stays pending until a call completes successfully.
  - A call that throws or returns a `null` task is a failure. The worker raises `Failed` with the
    item, and the hosting package writes `FailedReport`.
  - Any worker of the queue takes the report again after its lease, also after a crash.

  So it is written to be idempotent, like `HandleAsync`.
  [Reading the tables](storage.md#reading-the-tables) shows the reports still pending.
- **Its token** is cancelled when the worker's stop begins, and at the end of the report's lease,
  `LeaseDuration` after its take.
  - A call that stops at its token and needs longer than the lease never completes, and is taken
    again.
  - One that ignores its token may run beside the next taker's call for the same item.
  - A call that succeeds after its lease, or after the stop began, is still completed. The
    completion is refused, writing nothing, when another taker has completed the report already or
    a later death of the item replaced it.
  - A report cancelled at the stop stays pending.
- **It runs on a lane,** beside attempts, and holds no scope, on the thread pool. In a generic host
  each report gets a service scope and a handler of its own.
  - Reports and items share the lanes. When both are due, once the worker knows of the report, they
    take turns on each lane, so neither waits for more than one call of the other per lane.
  - A lane that an attempt frees takes due reports first, at most as many as there are free lanes.
    One that a report frees gives an item the first chance.
  - The worker knows of the report of its own give-up, of one its look found and of one that a
    claim of its own found due.

  The [limitations](#limitations) say when a report waits for a lane, and how reports whose calls
  run to the end of their lease slow the queue.
- **When none comes.** No report comes for:
  - a coalescing item that its give-up revived, because an enqueue came while it was held: it is
    not dead;
  - an item that was requeued or revived before its report, or deleted by retention.

  A report may still come after a requeue that came meanwhile.

### Deferring an item

Retry is for an attempt that failed: it counts, backs off, and ends dead at the limit, so that a
cause that never clears is seen. Defer is for an item that the handler knows must wait for a
condition it can check, such as other work that has to end first. Waiting counts nothing and
never ends on its own.

`WorkHandlerResult.Defer` is no failure: the item is waiting again. It is due the delay after the
database's now when the worker writes the defer, after the handler returned, so a long handler
defers from its end. The attempt is given back, so the claim after it has the same attempt
number.

Sample 12 defers a build of an application while an apply of the same application runs, as the
application's own table says:

```csharp
if (applyRuns)
{
    Console.WriteLine($"An apply of {application} runs: the build, attempt {item.Attempt}, waits a second.");

    return WorkHandlerResult.Defer(TimeSpan.FromSeconds(1));
}
```

A defer waits for a condition that the library does not see, such as work of another queue or
another system. The check is the handler's own and keeps nothing from starting after it. Two
items of one queue that must never run at once share a scope instead.

- **No reason, no backoff, no limit.** A defer stores no reason, and the item keeps the one it
  had. The queue's backoff does not apply. A defer is written as a defer also at the attempt limit
  and after the worker's stop began, so deferring never makes an item dead.
- **The hold ends:** the lease ends and so does the hold of the item's scope, so another item of
  the scope may run while the deferred one waits. A holder whose lease was reclaimed cannot
  defer: its attempt ends as `Refused`.
- **A coalescing item** waits after a defer with the attempts it had before the claim. An enqueue
  of its key then depends on the attempt that deferred:
  - When it was attempt 1, the enqueue makes the due time the earlier of the two. So an enqueue
    due at once ends the defer: the handler may then run before its delay, and checks its
    condition again.
  - When it was a later attempt, the enqueue keeps the due time, as for a retry.

  A mark to run again, from an enqueue while the item was held, stays through the defer. The item
  still waits for its delay, and runs once more after the run that completes it.
- **A log or run item** keeps its key active while it waits after a defer.
- **Each deferral costs** a claim, a run of the handler and one outcome write, so a short delay is the application polling its own condition.
- **A zero delay** makes the item due at once, so a handler that keeps deferring by zero has its
  item claimed again and again. A delay is zero to 3650 days; any other gives
  `ArgumentOutOfRangeException`.

### The handler's transaction

In a queue whose `HandleInTransaction` is on, the worker begins a transaction for each attempt on
the store's database, at READ COMMITTED. The handler gets it as `item.Transaction`, and writes in
it through its `Connection` and `DbTransaction`. After the handler returned, the worker writes the
attempt's outcome in it, as its last statement, and commits it.

**Its writes in that transaction commit only together with the outcome of its attempt:**
- A completion, a retry, a give-up, a defer and the release after a stop each commit them.
- A holder whose lease was reclaimed has its write refused by the fence. So the worker rolls its
  writes in that transaction back, and the attempt ends as `Refused`.

Both hold while the handler keeps its rule, below. The handler may still run more than once for an
item, so it stays idempotent, and its effects outside the transaction may happen more than once.

**When to use it:** for short, frequent items whose work is writes to the store's database. For
them, a transaction of the handler's own, beside the one in which the worker writes the outcome,
costs more than the work. Finishing an item then costs one statement in the handler's
transaction, and no second connection or transaction.

[The 0.5.0 baseline](../README.md#the-handlers-transaction) gives the connections, begins, commits,
statements and round trips per item with the option off and on, on each database.
[How a handler's writes commit with its item](explanations/handler-transaction.md) shows the
transaction step by step.

**When not to use it:**

- For long items. The transaction is open as long as the handler runs, and holds the locks of its
  writes. It holds back PostgreSQL's vacuum, MySQL's purge and SQL Server's version store. On
  PostgreSQL, a server whose `idle_in_transaction_session_timeout` is shorter than the longest
  pause between the handler's statements ends the session, and the attempt fails.
- For effects outside the database, such as a mail or a call of another service, which no
  transaction holds back.
- For writes to another database than the store's.

A coalescing queue recomputes a customer's total, a row of the application's table
`customer_total`, from the customer's orders, on PostgreSQL:

```csharp
public static readonly WorkQueue CustomerTotals = new(
    "customer-totals",
    WorkShapeEnum.Coalescing,
    new WorkQueueOptions { HandleInTransaction = true });

public sealed class CustomerTotalHandler : IWorkHandler
{
    private const string Sql = """
        INSERT INTO customer_total (customer, total)
        SELECT @customer, coalesce(sum(amount), 0) FROM customer_order WHERE customer = @customer
        ON CONFLICT (customer) DO UPDATE SET total = excluded.total
        """;

    public async Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        WorkTransaction transaction = item.Transaction!;

        await using DbCommand total = transaction.Connection.CreateCommand();
        total.Transaction = transaction.DbTransaction;
        total.CommandText = Sql;
        DbParameter customer = total.CreateParameter();
        customer.ParameterName = "@customer";
        customer.Value = item.Key!;
        total.Parameters.Add(customer);

        await total.ExecuteNonQueryAsync(cancellationToken);

        return WorkHandlerResult.Completed;
    }
}
```

On SQL Server and MySQL the handler is the same, with the statement of its database. SQL Server:

```sql
MERGE customer_total AS target
USING (SELECT @customer AS customer, coalesce(sum(amount), 0) AS total FROM customer_order WHERE customer = @customer) AS source
ON target.customer = source.customer
WHEN MATCHED THEN UPDATE SET total = source.total
WHEN NOT MATCHED THEN INSERT (customer, total) VALUES (source.customer, source.total);
```

MySQL:

```sql
INSERT INTO customer_total (customer, total)
SELECT * FROM (SELECT @customer AS customer, coalesce(sum(amount), 0) AS total FROM customer_order WHERE customer = @customer) AS source
ON DUPLICATE KEY UPDATE total = source.total
```

Sample 14 writes the total through EF Core instead. Its `DbContext` is built over the
transaction's connection, which it does not own, and joins the transaction before its first use:

```csharp
DbContextOptions<TotalsContext> options = new DbContextOptionsBuilder<TotalsContext>()
    .UseNpgsql(transaction.Connection)
    .Options;

await using var totals = new TotalsContext(options);
await totals.Database.UseTransactionAsync(transaction.DbTransaction, cancellationToken);
```

A `DbContext` that the container creates joins the same way, after
`Database.SetDbConnection(item.Transaction.Connection, contextOwnsConnection: false)`. Then
`Database.CurrentTransaction` is the joined transaction, and `SaveChanges` writes in it instead of
beginning a transaction of its own.

It joins without a retrying execution strategy, such as `EnableRetryOnFailure`, which throws on a
transaction that it did not begin: the worker retries the attempt. A context whose options enable
a retrying strategy, as sample 09's do, cannot join. So the handler builds options of its own over
the transaction's connection, as sample 14 does.

**The handler's rule.**

1. The handler never ends its transaction: no commit, no rollback, no dispose, and on MySQL no
   statement that commits implicitly, such as DDL or `LOCK TABLES`.
2. On SQL Server it begins no nested transaction either. A nested `BEGIN TRANSACTION` makes the
   outcome's write fail, as a counted failure.
3. After a database error of its own statements, such as a deadlock, the handler throws. It does
   not go on writing, because once the transaction has ended, a later write commits on its own,
   outside the fence, as [Limitations](#limitations) says.
   - On PostgreSQL and SQL Server it may instead recover through a savepoint of its own from an
     error that left the transaction open.
   - No savepoint recovers from an error that has already rolled the whole transaction back:
     - on MySQL, a deadlock;
     - on SQL Server, a deadlock, an error that aborts the batch and rolls the transaction back,
       such as a conversion error, or any error under `SET XACT_ABORT ON`.
4. It does not change the transaction's isolation, or use it after `HandleAsync` has returned.
5. It does not call `WakeAsync`: the worker arranges the wakes after its commit.

It enqueues through `item.Transaction.EnqueueAsync`, last, after its other writes. An enqueue
through a `WorkTransaction` that it joins itself over the same transaction, as sample 09 joins a
`DbContext`'s, commits with the outcome. But the worker does not wake its queues, so its items
start at the latest at the idle bound.

A `Retry`, a `GiveUp` and a `Defer` commit the handler's writes with the outcome, as a
`Completed` does. A handler whose writes must not stay throws instead of returning `Retry`: a
retry commits them, a throw rolls them back, and both count the attempt.

**Failures.** Whatever fails before the commit rolls the transaction back. The worker then writes
the attempt as a failure in a transaction of the store's own: counted, retried after the backoff,
or dead at the attempt limit. Such a failure is:
- the begin of the transaction;
- a throw or a `null` result of the handler;
- an enqueue in the transaction that failed, also one that the handler caught;
- the outcome's write, also when the session left the transaction because the handler or the
  server ended it.

So an outcome's write that throws is a counted failure, where without the option it leaves the
item to its lease. Writes that the handler committed itself, against its rule, stay committed.

A commit that fails leaves the item to its lease. The worker does not know whether the commit
happened, so it raises `Failed`, pauses for its `FailureDelay` and wakes no queue.

**What else to know:**

- The heartbeat runs on a connection of its own and never waits for the handler's transaction.
- The driver's pool holds at least `Lanes` + 1 connections for each worker of such a queue in the
  process, besides the application's own, as [Before you start](#before-you-start) says.
- The attempt timeout and the stop cancel the handler's token: a command that it cancels fails,
  the handler throws, and the transaction rolls back. A result that the handler returns after
  the stop began is still committed. A short `AttemptTimeout` suits such a queue.
- The hold of the item's scope ends with the outcome's write, at the commit, or after a rollback
  with the failure's write.
- `HandleDeadAsync` gets no transaction, also in such a queue.
- An enqueue in the transaction locks rows of the library until the commit:
  - One of the item's own key makes the heartbeat skip the item, as an application's enqueue does.
  - One of a key whose item another lane or worker holds keeps that holder's lease from being
    renewed, so its end cancels that handler. It also makes that holder's outcome's write wait for
    this commit.
  - Two handlers that enqueue into each other's keys deadlock, which fails one attempt.
  - On MySQL an enqueue of a new key that raced another keeps its gap lock until the commit.
- In the handler's transaction the application's rows are locked before the library's. An
  application transaction that enqueues the item's key and then writes rows that the handler
  writes can deadlock with it, which fails the handler's attempt. So the application writes its
  rows before its enqueue.

[Storage](storage.md#a-fenced-write-in-a-given-transaction) says how each provider writes the
outcome in the handler's transaction.

### Batch handlers

A batch handler implements `IWorkBatchHandler`. Its `HandleAsync` gets up to `BatchSize` items in
one call and returns one result per item, in the items' order. `AddWorkBatchWorker` registers its
worker, as sample 16 does:

```csharp
builder.Services.AddWorkBatchWorker<OrderLinesHandler>(Queues.OrderLineChanges, options => options.BatchSize = 50);
```

Without a generic host, the application creates a `WorkWorker` over the batch handler. The worker:
1. claims up to its free lanes times `BatchSize` items in one claim;
2. splits them, in the claim's order, into batches of at most `BatchSize`, the last one the
   shorter;
3. runs each batch as one call on one lane;
4. writes the outcomes of a batch in one command, each with its claim's fence.

A batch of any size costs one claim and one outcome command. One heartbeat per heartbeat interval
renews the leases of every item the worker holds. A worker of `BatchSize` 1 sends as many
statements as a worker on `IWorkHandler`. [README's Performance](../README.md#batch-handlers) shows
the statements per item and the items per second at `BatchSize` 1, 10 and 50 on each database.

[How a worker runs a batch](explanations/batches.md) follows a batch step by step.

#### When to use one

A batch handler is for:
- many small items, where one claim, one call and one outcome command per item cost more than the
  work;
- items that are cheaper to handle together, such as the changes of one order, which sample 16
  applies together and totals once.

It is not for:
- long items: a batch gains them nothing, and its items wait for the whole call and may fail
  together;
- a queue whose `HandleInTransaction` is on, whose items are handled one per transaction, as below.

A handler that needs no item's data, only that a group needs work, needs no batch either. An
example is a total that it recomputes from the application's own rows: a coalescing item keyed by
the group runs once for many enqueues of its key. Sample 16 needs each change, which a coalescing
item would lose, because it carries no payload. So it enqueues a log item per change.

#### How a handler groups its items

The worker hands the items over in the order of the claim and groups nothing. The handler groups
them by its own data, as sample 16 groups the changes by their order.

The items of one group may come in several batches:
- a group larger than `BatchSize`;
- items that fall due apart;
- a claim split over lanes.

So a handler's work on a group must hold when the group comes in parts. Sample 16's total does,
because it recomputes the total of an order from the application's rows.

The library keeps no order between calls. So two changes of one line that come in separate calls
may be applied in either order. A handler whose later change must win carries a version in its
payload and writes only a newer one. Sample 16's lines carry no version, so it keeps whichever
change it applied last.

On a scoped queue a claim takes at most one item per scope. So a batch holds at most one item of
each scope, and the items of one scope come in separate calls, one after the other.

#### How batches fill

The worker never waits to fill a batch: a call gets what was claimable together. A batch fills when
that many items are due at once:
- in a backlog;
- after one transaction enqueued them, as in sample 16;
- when their enqueues delayed them to one instant.

Items enqueued in separate transactions, each woken at once, usually go to separate calls. A caller
that wants them together delays each enqueue to a shared instant, such as the next whole ten
seconds. A fixed delay only moves each item by the same time and keeps them apart:

```csharp
// Due at the next whole ten seconds, so that the changes of those ten seconds share a batch.
long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
TimeSpan delay = TimeSpan.FromMilliseconds(10_000 - (now % 10_000));

await work.EnqueueAsync(Queues.OrderLineChanges, payload: change.ToPayload(), delay: delay, cancellationToken: cancellationToken);
```

The delay counts from the database's now. So the instant moves by the difference between the
process's clock and the database's, the same for each of its enqueues. Processes whose clocks
differ land on instants that differ by as much. The items still fall due a few milliseconds apart,
so a claim that comes between them splits them into two calls.

#### A throw fails the whole batch

The library cannot tell which item a throw belongs to. So each of these fails every item of the
batch:
- an exception;
- a `null` list;
- a list of another length than the batch;
- a `null` element.

Each item fails as a single attempt's failure: retried after the backoff of its own attempt, or
dead at the attempt limit, with the exception's `ToString()` as its reason. For a list that does
not fit, the exception is an `InvalidOperationException` that says what was wrong.

Items that fail together share a backoff where their attempts match, come back together, and may
die together. So do the items of a worker that dies holding a batch: each is claimed again after
its lease, and each item's attempt counts.

A handler isolates a bad item by returning a result for each item instead of throwing, such as a
retry for the bad one and a completion for the others. Sample 16 gives up an item whose payload is
not a line change, retries the changes of an order whose rows another transaction locks, and
completes the others:

```csharp
for (int i = 0; i < items.Count; i++)
{
    // An item that fails gets a result of its own; a throw would fail the whole batch.
    changes[i] = LineChange.TryParse(items[i].Payload);

    if (changes[i] is null)
    {
        results[i] = WorkHandlerResult.GiveUp("The payload is not a line change.");
    }
}

foreach (IGrouping<long, int> order in byOrder)
{
    // An order that fails retries its own lines alone.
    bool applied = await orders.TryApplyAsync(order.Key, order.Select(i => changes[i]!), cancellationToken);

    foreach (int i in order)
    {
        results[i] = applied ? WorkHandlerResult.Completed : WorkHandlerResult.Retry("Its order is locked.");
    }
}
```

An item claimed beyond the attempt limit, after an attempt whose lease ended without an outcome,
is given up in the outcome command without the handler. A batch with no other item calls no
handler.

#### No batch in the handler's transaction

The constructor of a batch worker refuses a queue whose `HandleInTransaction` is on, with
`ArgumentException`. The outcome of each item of such a queue commits with the writes of its own
transaction, one item per transaction, so an `IWorkHandler` handles it.

#### When the call is cancelled

Each item keeps its own lease. The token of the call is cancelled:
- at the stop;
- at the attempt timeout, which bounds the whole call;
- when the lease of any item of the batch ends: when a heartbeat is refused its claim because
  another claim took the item, or when the lease was not renewed in time.

What the worker then writes:
- **After the stop began, or after a heartbeat refused a claim of the batch before the timeout,**
  the worker releases. A `Completed` completes and a `Defer` defers. Any other result, a throw
  included, releases its item: it waits again at once, with the attempts it had before the claim.
  - The refused claim's own write is refused by the fence.
  - After a refusal, an item whose own lease had ended is not released: its result counts.
  - The stop hands the queue's signal on once per batch it released. A release after a refusal
    hands nothing on.
  - A heartbeat is refused before the worker's own count of the lease ends only when the
    database's clock runs ahead of the worker's. A lease lost to a slow or failed heartbeat ends
    by that count first, as in the next bullet.
- **Otherwise, after a lease of the batch ended or after the timeout,** every result counts as
  usual. A handler that stops at its token by throwing fails every item, counted. A claim whose own
  lease ended cancels the call, so its batch-mates spend an attempt if the handler throws.
- **The fence, not the token, decides who writes.** A result returned after the token was
  cancelled is still written for each item whose claim holds. It is refused for one that another
  claim took.

A handler that stops at its token returns `Completed` for the items it finished and `Retry` for the
rest, instead of throwing, so that the finished items are not run again. While the worker releases,
the rest are released. Sample 16 lets its call throw at the token, which is harmless there, because
applying a change again leaves the same rows.

`AttemptEnded`, the log lines, the counters and the gauges stay per item. A batch raises
`AttemptEnded` for each of its items after its one outcome command, in the batch's order.

An outcome command that fails, such as a deadlock victim, writes nothing. The worker raises
`Failed` once, and every item of the batch waits for its lease and is claimed again, its attempt
counted.

`HandleDeadAsync` is called for each dead item on its own, one report per lane.

#### Lock order

A caller that enqueues several keys in one transaction enqueues them in one of two ways:
- in one [batch enqueue](#a-batch-enqueue), which locks them in key order itself;
- or in key order, the keys of each queue on their own.

For keys without a character outside the Basic Multilingual Plane, key order is the order in which
`StringComparer.Ordinal` sorts them. Such a character sorts differently by database:
- **SQL Server** sorts it before U+E000–U+FFFF, as `StringComparer.Ordinal` does. So on SQL Server
  `StringComparer.Ordinal` fits every key.
- **PostgreSQL and MySQL** order keys by code point, so such a character sorts after
  U+E000–U+FFFF. There, keys with such a character are sorted by code point, as their UTF-8 bytes
  compare.

The reason is the outcome command. It locks the items of its batch in key order, the binary order
of the keys, whatever the order of the batch, as [Storage](storage.md#the-provider-contract) says.
So two batches over the same items never wait for each other in a cycle. Neither do a batch and a
caller's transaction that enqueues the batch's keys in key order.

A caller's transaction that enqueues several keys of a held batch out of key order can deadlock
with the batch's outcome command. The database then ends one of the two:
- the caller's transaction, whose enqueue fails with the driver's deadlock error, and which the
  caller retries;
- or the outcome command, which writes nothing and leaves the batch to its leases, as above.

The outcome command writes the whole batch. So a caller's transaction that holds any of its items,
such as by an enqueue of its key, makes the command wait for that transaction. The batch's lane
stays busy meanwhile. The heartbeat skips each item that the command or the caller has locked, so
its lease is not renewed, but no other claim takes a locked item either. Once the attempt timeout
has passed, the heartbeat renews no lease of the batch at all, so another claim may take an item
that is not locked. The fence still decides each outcome.

The command waits until that transaction ends, or until it is ended first:
- by the command timeout of the application's connection, 30 seconds by default in each driver.
  No store sets it, so the connection string decides: `Command Timeout` for Npgsql and
  Microsoft.Data.SqlClient, `Default Command Timeout` for MySqlConnector;
- or by a lock timeout of the database, such as MySQL's `innodb_lock_wait_timeout`.

It then fails as above, and the batch runs again once its leases end. So keep such transactions
short, or choose a smaller `BatchSize`.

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

With identical replicas, each running the same workers, the signal host runs in a small
process of its own, or in one replica chosen for it, and every other replica is its client.
The host may restart at any time: after a reconnect every worker does one full pass, which
finds the work committed meanwhile, as
[Moltaro.Signals](https://github.com/andrton/Moltaro.Signals) describes.

Without a reachable signal host a wake reaches no worker. The workers still find the items,
but only at their idle bound, `WorkWorkerOptions.IdleBound`, one minute by default.

The metric `moltaro.work.idle_claims` shows it: it counts the items that workers found only
at their idle bound, so a missing wake shows as a rising count. See [Metrics](#metrics).

### Waking a queue without an enqueue

`WorkClient.WakeAsync(queue)` sets a queue's signal immediately, without
an enqueue. One waiting worker of the queue, in any process that reaches the same signal host,
claims what is claimable.

- It sends no statement to the database.
- It never waits for its signal client to connect. On a connected client it waits for the host's
  answer, at most the client's `DeadPeerTimeout`.
- A second call, or one for a queue without work, costs at most one claim by an idle worker.

Two cases need it.

**Work that another process committed.**

- *When:* a process that cannot wake the workers enqueues and commits, and its wake reaches no
  worker. Such a process is, for example, a command-line tool that ends before its signal client
  could connect, or an isolated child process without a signal connection.
- *What to call:* the application that runs the tool, or the parent of the child process, wakes
  each queue the process may have written to once it has ended. So its items do not wait for the
  idle bound.
- *Without it:* a tool started by hand, by no application, leaves its work to the workers' idle
  bound unless something wakes the queue.

Sample 15 wakes the queue after a tool's run. An application that starts the tool as a process
waits for its end first:

```csharp
using Process tool = Process.Start("rebuild-index")!;
await tool.WaitForExitAsync(token);

SignalSetResult woken = await client.WakeAsync(Queues.AdminJobs, token);
```

**A signal lost while the signal client was disconnected.**

- *When:* a wake that a process makes while its signal client is not connected reaches no host,
  then or later.
- *What to call:* at every connection of its client, the first included, `StateChanged` with
  `Connected`, the process wakes each queue it enqueues into. At the first connection this is
  harmless, and it covers the wakes made before it.
- *Why the workers do not cover it:* a worker's full pass after its own reconnect does not cover
  these wakes. It may come before this process reconnected, and it does not come at all when only
  this process lost its connection.

A hosted application attaches the handler to the `SignalClient` that it resolves after `Build()`
and before `Run()`, so that the handler sees the first connection:

```csharp
signalClient.StateChanged += (_, changed) =>
{
    if (changed.State == SignalConnectionStateEnum.Connected)
    {
        _ = WakeQueuesAsync();
    }
};

// The wakes after a connection. The handler discards the task instead of awaiting it, because
// Moltaro.Signals makes an exception of a handler an unhandled exception of the process; a wake
// that fails is covered by the workers' idle bound.
async Task WakeQueuesAsync()
{
    foreach (WorkQueue queue in new[] { Queues.InvoiceTotals, Queues.MailOut })
    {
        await client.WakeAsync(queue);
    }
}
```

The result is the `SignalSetResult` of Moltaro.Signals' set:

- `Applied` with `Groups` 1 or more: the host applied the set, and a worker of the queue
  listens somewhere in the deployment. It counts every group with a member on the queue's key
  and on its ancestors `moltaro.work` and `moltaro`. So a member of the application's own there
  adds to the count, also while no worker listens.
- `Applied` with `Groups` 0: no worker of the queue listens. A worker that starts later does a
  full pass and finds the work.
- `Unavailable`: the host did not confirm the set, because the client was not connected, or
  its connection was lost before the host's answer, when the set may have taken effect. Calling
  again once the client is connected is harmless. Otherwise the idle bound covers it.

## Upgrading

Every version from 0.2 on uses schema version 2, so what a section below says of a version holds
for every later one. A team that skips versions reads each section from its own version
up. The changelog's section of each version lists the changes of its public contract.

### Upgrading from 0.5

Schema version 2 stays in place. Update the core, hosting and provider packages together.
Rebuild implementations of `IWorkStore`, including decorators and test doubles.
`WriteOutcomesAsync` now returns `WorkOutcomeResult`. Return one fence flag per item
in `Written`, the next waiting item's delay in `UntilDue` and whether a report is due in
`ReportDue`. Single handlers use this path outside their transaction too.
The last argument of `WorkClaimResult` is now the delay until the next report,
`UntilReport`. Pass zero for a due report and null for none. This lets a worker keep
a failed report's retry deadline without a separate query.

### Upgrading from 0.4

0.5 changes no schema, so the upgrade is a package update:

- **Every package of a process together.** `Moltaro.Work`, the provider and
  `Moltaro.Work.Hosting` move to 0.5 together. A provider of 0.4 beside the core of 0.5 lacks the
  two new members of `IWorkStore`. It fails with a `TypeLoadException` where the process first
  creates its store, and the message names a member that has no implementation.
- **Side by side, and back.** Processes of 0.4 and 0.5 work side by side on version 2:
  - a worker of 0.5 claims, renews and writes single outcomes as a worker of 0.4 does: the same
    rows, locked in the same order;
  - the outcome command of a batch writes the rows that the single writes write;
  - a batch enqueue writes the rows of single enqueues, which a worker of 0.4 runs.

  A rollback to 0.4 needs nothing of the database.
- **Moving a queue to a batch handler.** Replace the queue's `AddWorkWorker` with
  `AddWorkBatchWorker`, because a container takes one worker per queue:
  - its handler implements `IWorkBatchHandler`;
  - its options set `BatchSize`, which is 1 by default, so a worker that leaves it gets one item
    per call;
  - `Lanes` × `BatchSize` is at most 1,000, or the start fails.

  [Batch handlers](#batch-handlers) says more. During the rollout, the processes of 0.4 keep their
  single-item workers of the queue beside the batch workers of 0.5. A queue whose
  `HandleInTransaction` is on has no batch worker.
- **A class that implements `IWorkStore`**, such as a store, a decorator or a test double,
  implements `WriteOutcomesAsync` and `EnqueueManyAsync`. Both are required and have no default.
  Built against 0.4 and not rebuilt, it fails with the same `TypeLoadException`.
- **MySQL.**
  - A batch enqueue needs the right CREATE TEMPORARY TABLES for the database user through which
    the application enqueues. A single enqueue does not need it.
  - The [checklist](#mysql) now states two settings of a session: `sql_mode` without
    `NO_BACKSLASH_ESCAPES`, and `sql_safe_updates` off on the store's connections. Neither is new:
    the store of 0.4 needed both.
- **The public contract.** Its changes are listed in the
  [changelog's section of 0.5.0](../CHANGELOG.md#050).

### Upgrading from 0.3

0.4 changes no schema, so the upgrade is a package update:

- **Every package of a process together.** Update every Moltaro.Work package of a process
  together. An update of `Moltaro.Work.Hosting` alone brings in a provider of 0.3 beside the core
  of 0.4. Such a provider fails at each look of its workers with a `MissingMethodException`,
  because the `WorkNextDue` that it constructs has changed.
- **Side by side, and back.** Processes of 0.3 and 0.4 work side by side on version 2, because a
  look of 0.4 only reads more. A rollback to 0.3 needs nothing of the database.
- **The gauge of dead items.** Only the workers of 0.4 report the gauge `moltaro.work.dead_items`.
- **A class that implements `IWorkStore`** and constructs `WorkNextDue` sets its new `DeadItems`,
  which the compiler requires of a positional construction and of an object initializer alike.
  Built against 0.3 and not rebuilt, it does what the
  [changelog's section of 0.4.0](../CHANGELOG.md#040) says:
  - fails with a `MissingMethodException` where it constructs or deconstructs `WorkNextDue`
    positionally;
  - reports no dead items where it builds it with an object initializer.

### Upgrading from 0.2

0.3 changes no schema, so the upgrade is a package update:

- **Side by side, and back.** Processes of 0.2 and 0.3 work side by side on version 2, because a
  claim of 0.3 only reads more. A rollback to 0.2 needs nothing of the database.
- **`HandleInTransaction`.** A queue turns it on once every process of the queue runs 0.3,
  because every process declares a queue with the same options.
- **The public contract.** Its changes, among them those that a class implementing `IWorkStore`
  meets, are listed in the [changelog's section of 0.3.0](../CHANGELOG.md#030).

### Upgrading from 0.1

0.2 needs schema version 2, which adds one table, `moltaro_work_report`, to the tables of 0.1. Its
workers refuse version 1 at their start, so the database comes first, then the workers:

1. **Bring the database to version 2.** `ApplySchemaAsync` of the store of 0.2 does it, or a
   migration tool applies the script of version 2, which `GetSchemaScript(2)` returns.
   - It may run while the processes of 0.1 work. Creating the table takes no lock on the item
     table, and a process of 0.1 that already runs goes on claiming and writing items on version 2.
   - Where another role applies the script, grant the application's role the same rights on
     `moltaro_work_report` as on `moltaro_work_item`. The worker's check does not test them, and
     without them its looks and give-ups fail.
2. **Deploy the processes of 0.2.** A worker that starts on version 1 ends its run with an
   `InvalidOperationException` that names both versions and says how to bring the database up. A
   process that only enqueues may be deployed before or after the upgrade: an enqueue of either
   version works on a schema of either version.

An application that calls `ApplySchemaAsync` at its start, as sample 04 does, makes both steps
in one deployment. Its first process of 0.2 brings the database up before its workers run, and
several processes may call it at once.

A process of 0.1 that is started after the upgrade, by a restart during a rollout or by a rollback:
- **If it applies the schema or runs workers, it does not keep running.** Its `ApplySchemaAsync`
  at its start refuses version 2, so the application does not start. Without that call, its
  workers' check refuses version 2, and a worker whose run fails stops a generic host, by .NET's
  default.
- **If it only enqueues, it keeps running and works.**

So a rollback goes to a build of 0.2 or later: nothing brings a schema down.

On MySQL, a row of version 1 may stay beside the row 2 until the next `ApplySchemaAsync` of 0.2.
It may be left by:
- a call of 0.1 that ran beside the upgrade;
- a step 2 that stopped between its insert of the row 2 and its delete of the row 1.

A process of 0.1 that reads it starts, and claims and writes items, because version 2 only adds a
table.

Some dead items are never reported to `HandleDeadAsync`:
- an item that a worker of 0.1 gives up on version 2, one that already ran during the upgrade or,
  on MySQL, one that started beside such a row of version 1. It gets no report, and retention still
  deletes it;
- an item that was dead before the upgrade, because the table of the reports starts empty.

An application that needs to tell of those reads the dead items whose `finished_at`, the time they
died, falls before the end of the rollout. It does so with its own query, as
[Reading the tables](storage.md#reading-the-tables) shows.

`SchemaScript` of 0.1 is gone. `GetSchemaScript(1)` returns its text, and `GetSchemaScript(2)` the
step of version 2, so a migration that used `SchemaScript` changes with the package update. A
migration tool applies each script once, in the order of the versions. It applies the scripts of
versions 1 and 2 to a new database, and the script of version 2 to a database of 0.1.
[The schema](storage.md#the-schema-version-2) says what each step does.

The [changelog's section of 0.2.0](../CHANGELOG.md#020) lists the changes of the public contract.
Among them are a new outcome `Deferred` that `AttemptEnded` reports, and a `Failed` that is also
raised for a report.

## Log lines

A worker that `AddWorkWorker` registers writes these lines through the container's
`ILoggerFactory`, in the category `Moltaro.Work.WorkWorker`. Their named values are structured
properties; the message text is not part of the contract. A completed attempt, a released one,
a deferred one and a retry that the handler asked for write nothing. A worker over a batch handler,
which `AddWorkBatchWorker` registers, writes them for each item of a batch, and one
`FailedWorker` for an outcome command that failed.

| Event | Level | When | Values |
| --- | --- | --- | --- |
| 1 `RetriedAttempt` | Warning | An attempt failed, and its item is retried. The handler threw, returned no result or ran longer than its attempt timeout, or a batch handler returned a list that does not fit. Or, under `HandleInTransaction`, the transaction could not begin, an enqueue in it failed or the outcome's write in it failed | `Queue`, `ItemId`, `Attempt`, and the exception |
| 2 `DeadItem` | Error | An item is dead; also a coalescing item that its give-up revived, which is waiting again and gets no report | `Queue`, `ItemId`, `Attempt`, `Reason`, and the exception when it is set |
| 3 `RefusedWrite` | Warning | The fence refused a write of the worker, because the lease of the attempt was lost and the item has a new holder | `Queue`, `ItemId`, `Attempt`, and the exception when it is set |
| 4 `FailedWorker` | Error | A statement of the worker failed, or under `HandleInTransaction` the commit of an attempt's transaction: it raised `Failed` without an item | `Queue`, and the exception |
| 5 `FailedReport` | Warning | The report of a dead item failed: it raised `Failed` with the item, because `HandleDeadAsync` threw or returned no task, and the report is taken again after its lease | `Queue`, `ItemId`, and the exception |

An application without the hosting package subscribes to the two events of its `WorkWorker`
and writes what it needs:

- `AttemptEnded`, raised once for every attempt whose outcome the worker wrote, or whose write
  the fence refused, with the item, its outcome, its reason and its exception;
- `Failed`, raised when the worker handles a failure before its stop began:
  - once for every statement of the worker that failed, with its exception;
  - once for every report of a dead item that failed, with its exception and its item.

Both are raised on the worker's loop, so a subscriber does little, and a subscriber that throws
ends the worker's run. Sample 03 writes a line from `Failed`:

```csharp
worker.Failed += (_, failed) =>
    Console.WriteLine($"The worker of {queue.Name} failed and tries again: {failed.Exception.Message}");
```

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
| `moltaro.work.dead` | Counter, `{item}` | `moltaro_work_dead_total` | Each attempt reported as `Dead`, also for a coalescing item that its give-up revived, which is waiting again and gets no report |
| `moltaro.work.deferrals` | Counter, `{item}` | `moltaro_work_deferrals_total` | Each attempt reported as `Deferred`; a deferral is not a retry, so `retries` does not count it |
| `moltaro.work.idle_claims` | Counter, `{item}` | `moltaro_work_idle_claims_total` | The items a worker found only at its idle bound |
| `moltaro.work.depth` | Gauge, `{item}` | `moltaro_work_depth` | The queue's waiting items, due or not |
| `moltaro.work.oldest_due_age` | Gauge, `s` | `moltaro_work_oldest_due_age_seconds` | How long the oldest due item has waited, 0 when none is due |
| `moltaro.work.dead_items` | Gauge, `{item}` | `moltaro_work_dead_items` | The dead items that the queue keeps, however long ago they died: exact up to 10,000; 10,001 means more than 10,000 |

Depth, oldest due age and dead item gauges are snapshots. They refresh at the initial idle
wait, at idle bounds and after retention batches. A busy worker can finish a claim before
refreshing them. Use the event counters to follow individual attempts between snapshots.

What to know when reading them:

- An item that a signal and the idle bound bring at the same moment counts as an idle claim.
- `oldest_due_age` includes an item behind a held scope. It rises while a long item holds
  its scope, which is serialization, not a backlog.
- `dead` counts the items as they die. An increase over a time range misses an item that died
  before the range began, and a process that restarts counts from zero again. A coalescing item
  that its give-up revived counts in `dead` only, because it is waiting again.
- `dead_items` counts the dead items that the queue keeps, however long ago they died, those
  already reported to `HandleDeadAsync` included.
  - It falls only when a requeue, or an enqueue that revives a coalescing one, makes an item wait
    again, or when retention deletes it after the queue's `DeadRetention`, 30 days by default.
  - It is exact up to 10,000, and 10,001 means more than 10,000, because a look counts no further.
    A look stops there so that the dead items that a broken handler piles up within the retention
    cost each look no more than 10,001 do.
- The gauges come with the question a worker already asks the database, of when its queue
  next has an item to claim, a report to take or an item to delete, so they cost no statement
  more. The count of the dead items adds to the time of every such question, as
  [Limitations](#limitations) says.
- Each process reports what its workers last found: the workers of one queue in one process
  write one series.
- Under a steady backlog, while every claim takes all the items it asks for, the gauges are
  refreshed about once per idle bound.

## Limitations

What the library does not do, and what some operations cost, each with where it is explained.
What it is not at all — a message broker, a scheduler of cron expressions, a workflow engine,
a dashboard — is in [concept §7](concept.md#7-non-goals-and-possible-later-work).

- **At least once, never exactly once:** a handler may run again for an item, so handlers are
  idempotent. Under `HandleInTransaction` its writes in the attempt's transaction commit only
  together with the outcome of its attempt, but its other effects may happen more than once.
  [Concept §3, rule 9](concept.md#rules).
- **No ambient transaction:** an application joins its ADO.NET `DbTransaction`; a
  `TransactionScope` is not supported, and nothing is enqueued outside the application's
  transaction. [Concept §7](concept.md#7-non-goals-and-possible-later-work).
- **No ordering and no priorities:** a scope serializes its items but does not order them, and
  nothing orders items across scopes. [Concept §3, rule 10](concept.md#rules).
- **No read API:** an application reads the tables with its own SQL, read only.
  [Reading the tables](storage.md#reading-the-tables).
- **A lost wake costs up to an idle bound:** without a reachable signal host, or without
  `WorkTransaction.WakeAsync` after a commit, items start at the workers' idle bound. That holds
  unless a process that reaches the host wakes their queues with `WorkClient.WakeAsync`.
  - A lost hand-on of a busy worker costs the same.
  - A due time that only a worker that crashed knew, such as that of its own retry, waits for
    another worker's idle bound.

  [Waking a queue without an enqueue](#waking-a-queue-without-an-enqueue),
  [How a worker wakes](explanations/waking.md).
- **`WorkClient.WakeAsync` wakes one queue:** there is no wake of every queue at once, and its
  result does not say whether work waits.
  [Waking a queue without an enqueue](#waking-a-queue-without-an-enqueue).
- **No limit to deferring:** an item whose handler keeps deferring waits forever, is never dead
  and writes no log line. The counter `moltaro.work.deferrals` shows it. A handler that needs a
  bound keeps one in its own data and gives the item up.
  [Deferring an item](#deferring-an-item).
- **No downgrade:** a database brought to schema version 2 stays there, so a rollback goes to a
  build of 0.2 or later.
  - A process of 0.1 that applies the schema or runs workers, started on it, does not keep
    running: its `ApplySchemaAsync` or its workers' check refuses version 2. One that already runs
    goes on.
  - On MySQL, a call of 0.1 beside the upgrade, or an upgrade stopped halfway, may let 0.1 start
    until the next `ApplySchemaAsync` of 0.2 or later.

  [Upgrading from 0.1](#upgrading-from-01).
- **A report is at least once, and does not always come:** `HandleDeadAsync` runs again for a dead
  item after a call that failed, a completion that failed or a crash. It also runs beside the next
  taker's call when a call ignores its token past the report's lease. It may come after a requeue
  that came meanwhile. It does not come for a coalescing item that its give-up revived, nor once
  the item was requeued or revived before its report, or deleted by retention.
  [Reporting a dead item](#reporting-a-dead-item).
- **A report can come late:** it waits for a free lane of a worker of its queue, taking turns with
  due items, and for a worker at all. A report that fails is taken again once per lease, without a
  backoff or a limit, and a report is not handed on to another worker.
  [Reporting a dead item](#reporting-a-dead-item),
  [What waiting costs](storage.md#what-waiting-costs).
- **A hanging report slows its queue:** a report whose call runs to the end of its lease holds a
  lane for a lease at each turn. So while as many such reports as the worker has lanes keep
  failing, the worker runs about one item, or one batch, per lease per lane.
  [Reporting a dead item](#reporting-a-dead-item).
- **Items reported to nothing:** an item that a worker of 0.1 gives up on schema version 2, during
  a rollout, gets no report at all. An item whose report a worker takes whose handler lacks
  `HandleDeadAsync`, or has a method that does not implement it, is reported to the default, which
  does nothing. [Reporting a dead item](#reporting-a-dead-item).
- **A backlog of stale reports drains slowly:** requeues and revivals that come while reports keep
  failing leave stale reports behind, and the live reports behind them wait. The takes delete them:
  - at about the free lanes per idle bound, in a queue whose workers wait;
  - with a take on each lane that an attempt frees, in one whose claims keep the lanes full.

  [What waiting costs](storage.md#what-waiting-costs).
- **Limits that the schema fixes:** a queue name is at most 100 characters, a key and a scope
  at most 200, and a key or a scope does not end with a space, because SQL Server ignores
  trailing spaces when it compares. [The schema](storage.md#the-schema-version-2).
- **The question for the next due time grows with the queue:** it counts the queue's waiting items,
  and its dead items up to 10,001, so its cost grows with them. Dead items fill no lane, so a worker
  that keeps up with its queue counts them at every look.
  [The provider contract](storage.md#the-provider-contract).
- **A scoped claim reads past a crowded scope:** where many items of one scope fall due before
  those of other scopes, a claim reads each of them. Its next due time reads each later item of a
  held scope that falls due before the first item of a free scope.
  [The provider contract](storage.md#the-provider-contract).
- **A throw fails a whole batch:** the library cannot tell which item of a batch a throw belongs
  to. So an exception of a batch handler, or a list of results that does not fit, fails every item
  of the batch. A worker that dies holding a batch counts the attempt of each item. Items that fail
  together share a backoff and may die together. A handler isolates a bad item with a result
  per item. [A throw fails the whole batch](#a-throw-fails-the-whole-batch).
- **A batch is never filled by waiting:** a call gets the items that were claimable together.
  Items enqueued apart go to separate calls, unless their enqueues delay them to one instant.
  [How batches fill](#how-batches-fill).
- **No batch handler under `HandleInTransaction`:** the constructor of a batch worker refuses such a
  queue, whose items are handled one per transaction.
  [No batch in the handler's transaction](#no-batch-in-the-handlers-transaction).
- **A lost lease cancels a whole batch:** the lease of one item that ends cancels the call of its
  batch. If the handler then throws, every item of the batch spends an attempt.
  [When the call is cancelled](#when-the-call-is-cancelled).
- **Lock order with a batch:** a caller's transaction that enqueues several keys of a held batch out
  of key order can deadlock with the batch's outcome command. The database ends one of the two. If
  it ends the caller's transaction, its enqueue fails with the driver's deadlock error, and the
  caller retries. If it ends the outcome command, that writes nothing and leaves the batch to its
  leases. [Lock order](#lock-order).
- **A caller's lock holds a whole batch:** a caller's transaction that holds one item of a batch
  delays the outcome of the whole batch, and keeps its lane busy until it ends. A timeout of the
  command may end the wait first, and then the whole batch runs again. [Lock order](#lock-order).
- **A batch enqueue takes at most 1,000 requests,** a limit of the library, not an option. A caller
  sorts a longer list first, stably, by queue name and key, and then splits it into calls of the
  same transaction. [A batch enqueue](#a-batch-enqueue).
- **A batch enqueue keeps the request order in its effects, not in its ids:** its new items may get
  their ids, and be claimed, in another order than their requests.
  [A batch enqueue](#a-batch-enqueue).
- **Part of a failed batch enqueue can stand until the rollback:** SQL Server and MySQL undo only
  the failed statement for some errors. The call's other writes then stay in the transaction until
  the caller rolls it back. [A batch enqueue](#a-batch-enqueue).
- **Strict reads of the tables take locks:** on SQL Server a read at REPEATABLE READ or
  SERIALIZABLE, and on MySQL a read at SERIALIZABLE, in a transaction of the application, makes
  claims and writes wait. [Reading the tables](storage.md#reading-the-tables).
- **SQL Server: concurrent enqueues wait for each other in tempdb,** so they write fewer items
  per second than on PostgreSQL and MySQL. [SQL Server](storage.md#sql-server).
- **MySQL can commit after a failed enqueue:** MySQL can commit a transaction after one of its
  statements failed. A transaction that commits after its enqueue failed, instead of rolling back,
  may leave an item that no write can end. [MySQL](storage.md#mysql).
- **MySQL: an enqueue changes `LAST_INSERT_ID()`,** a batch enqueue too. So an application reads
  the id of its own insert before the enqueue. [MySQL](storage.md#mysql).
- **MySQL: a batch enqueue needs CREATE TEMPORARY TABLES** for the database user of the caller's
  connection, which a single enqueue does not. It leaves its temporary table in the session.
  [MySQL](storage.md#mysql).
- **MySQL: `max_allowed_packet` bounds one command,** a batch enqueue and the outcome command of a
  batch handler among them. A larger command fails. [The checklist of MySQL](#mysql).
- **MySQL: gap locks:** in two cases, enqueues of other keys wait for the transaction of an
  enqueue. At REPEATABLE READ or SERIALIZABLE, these gap locks can also end concurrent
  transactions that each make many enqueues, single or in a batch, in a deadlock (1213), which the
  caller retries.
  [MySQL](storage.md#mysql).
- **The handler's transaction is open as long as the handler runs:** it holds the locks of the
  handler's writes and enqueues, and holds back PostgreSQL's vacuum, MySQL's purge and SQL
  Server's version store, so the option is for short items.
  [The handler's transaction](#the-handlers-transaction).
- **The handler's transaction is always READ COMMITTED:** there is no choice of isolation, and
  the handler does not change it. [The handler's transaction](#the-handlers-transaction).
- **A commit of the handler's transaction that fails costs a lease and a pause:** the worker
  leaves the item to its lease and pauses for its `FailureDelay`. If the commit happened, the
  queues that the handler enqueued into are not woken, and their items wait up to an idle bound.
  [The handler's transaction](#the-handlers-transaction).
- **Lock order with the handler's transaction:** an application transaction that enqueues an
  item's key and then writes rows that its handler writes can deadlock with that handler's
  transaction, which fails the attempt. [The handler's transaction](#the-handlers-transaction).
- **An enqueue in the handler's transaction locks until the commit:** one into a key that
  another worker holds keeps that holder's lease from being renewed, and two handlers that
  enqueue into each other's keys deadlock. [The handler's transaction](#the-handlers-transaction).
- **`HandleDeadAsync` has no transaction,** also in a queue whose `HandleInTransaction` is on.
  [Reporting a dead item](#reporting-a-dead-item).
- **A database error that a handler swallows:** on SQL Server many errors, such as a constraint
  violation or a lock timeout, undo only their statement. So does a lock wait timeout on MySQL. A
  handler that swallows one commits the rest of its writes in its transaction with the
  outcome, which the library cannot see. On PostgreSQL the error aborts the transaction, and the
  outcome's write fails, unless the handler recovered through a savepoint of its own. EF Core's
  `SaveChanges` does so in a transaction that is already open.
  [The handler's transaction](#the-handlers-transaction).
- **Writes after the handler's transaction ended commit on their own:** against the handler's
  rule, the transaction may end under the handler, such as by its own commit or by a deadlock that
  it caught. Its later writes on the attempt's connection then run in autocommit and commit at once,
  without the outcome and outside the fence, also for a holder whose lease was reclaimed. The
  outcome's write still fails, so the attempt is counted or refused, and no item is lost.
  [A fenced write in a given transaction](storage.md#a-fenced-write-in-a-given-transaction).
- **A handler that commits and begins again,** against its rule, has its writes before that commit
  committed without the fence. On PostgreSQL, and on MySQL in SQL, no check sees it, and the
  outcome is written in the new transaction. On SQL Server, and on MySQL through the API, the
  outcome's write fails, and on SQL Server the writes after the new begin never commit.
  [A fenced write in a given transaction](storage.md#a-fenced-write-in-a-given-transaction),
  [SQL Server](storage.md#sql-server).
- **No integration with a data access layer** such as Entity Framework Core: the application
  joins the transaction of its `DbContext` itself, as
  [sample 09](../src/Moltaro.Work.Samples/09-EfCore) shows. A handler under `HandleInTransaction`
  enqueues through `item.Transaction` instead: the worker does not wake the queues of a
  `WorkTransaction` that the handler joined itself.
  [The handler's transaction](#the-handlers-transaction).
- **No binding of options from `IConfiguration`, no health checks and no logging inside the
  core:** the options are set in code, and the hosting package writes the log lines.
  [Log lines](#log-lines).
- **No configurable table names:** the tables live in the connection's default schema.
  [The schema](storage.md#the-schema-version-2).
- **No migration runner:** the store brings only its own schema up, through the steps that a
  database lacks, or the application applies the script of each step with its own migration
  tool, by decision D11.
  [Concept §6](concept.md#6-decisions).
