<!-- One line per paragraph and per list item: a section opens the notes of its GitHub Release, which show every line break. -->
# Changelog

What changed for a user in each version of Moltaro.Work, newest first.

## 1.0.3

- `WorkTransaction.WakeAsync` no longer signals a queue immediately for future work alone. A client keeps the earliest delayed wake per queue, including across single and batch enqueues. Immediate and elapsed delays still signal at commit.
- The built-in providers account for an earlier due time retained by an existing key in the same database request. Workers still recover missed signals at their idle bound.

Update all Moltaro.Work packages in a process together. No migration or configuration change is required. Schema version 2 and the supported .NET, driver and database versions are unchanged from 1.0.2.

## 1.0.2

- Fixed repeated PostgreSQL warnings of the form `SET LOCAL can only be used in transaction blocks` during store operations. The store still uses READ COMMITTED and disables JIT for scoped claims. A claim and a standalone outcome still take one database request each.

Update the Moltaro.Work packages in a process together. The public API, schema version 2 and supported .NET, driver and database versions are unchanged from 1.0.1. No migration or configuration change is required.

## 1.0.1

- A single successful outcome reuses the fenced completion SQL for its queue shape. It skips batch encoding and still returns scheduling information in the same request on PostgreSQL, SQL Server and MySQL. The provider contract and schema version 2 are unchanged.
- The measurement program accepts `--single` to compare isolated items. For frequent short jobs on PostgreSQL, we recommend [Npgsql automatic preparation](https://github.com/andrton/Moltaro.Work/blob/v1.0.1/docs/guide.md#prepared-statements-for-postgresql). The application enables it on its data source. Pool reset behavior is unchanged.

Update the Moltaro.Work packages in a process together. No migration is required. The supported .NET, driver and database versions are unchanged from 1.0.0.

## 1.0.0

- A short isolated item or one batch now costs two store requests after the wake, one claim and one outcome command. This excludes the producer, handler work, connection resets, startup, timed maintenance and heartbeats. SQL Server and MySQL run multi-statement writes inside a transaction in the request. PostgreSQL uses the command's implicit transaction.
- Provider API change. `IWorkStore.WriteOutcomesAsync` returns `WorkOutcomeResult` with `Written`, `UntilDue` and `ReportDue`. Workers use it for single items outside a handler transaction too. The final argument of `WorkClaimResult` is now `UntilReport`, a nullable duration. `ReportDue` is true at zero. Rebuild custom stores and decorators with the core.
- Queue depth, oldest due age and dead item gauges are sampled at the initial idle wait, at idle bounds and after retention batches. An ordinary wake or completion no longer counts the queue.
- Requeue keeps a separate commit so cancellation cannot hide a committed requeue from the caller. Schema version 2 is unchanged. No migration or stored procedures are required.

Update all packages in a process together. See [Upgrading from 0.5](https://github.com/andrton/Moltaro.Work/blob/v1.0.0/docs/guide.md#upgrading-from-05). The supported .NET, driver and database versions are unchanged from 0.5.0.

## 0.5.0

What is new, on all three databases:

- A batch handler gets up to `BatchSize` items in one call and returns one result per item. It implements the new `IWorkBatchHandler`, and the new `AddWorkBatchWorker` registers its worker. See [Batch handlers](https://github.com/andrton/Moltaro.Work/blob/v0.5.0/docs/guide.md#batch-handlers).
- The new option `WorkWorkerOptions.BatchSize` is 1 to 1,000, 1 by default, and `Lanes` × `BatchSize` is at most 1,000.
- A batch of any size costs one claim and one outcome command. Each item keeps its own lease, fence and result.
- A throw, or a list of results that does not fit the items, fails every item of the batch, each as a failed attempt of its own.
- A batch enqueue, the new overload of `WorkTransaction.EnqueueAsync`, takes a list of up to 1,000 `WorkEnqueueRequest`. It writes them in one command of the caller's transaction, into any queues and shapes, with the results of the single enqueues in request order. See [A batch enqueue](https://github.com/andrton/Moltaro.Work/blob/v0.5.0/docs/guide.md#a-batch-enqueue).
- The explanation [How a worker runs a batch](https://andrton.github.io/Moltaro.Work/explanations/batches.html) follows a batch and a batch enqueue step by step, animated.
- Samples 16 and 17 show a batch handler and a batch enqueue.

Fixed:

- On SQL Server, an enqueue of a key whose item another transaction locks now fails with error 1222 once its wait passes the caller's `LOCK_TIMEOUT`. Since 0.1.0, its loop went round again instead, for as long as that transaction held the item.
- On SQL Server, batch enqueues of distinct keys in concurrent transactions no longer deadlock in a large queue, because every read that locks a key's entry locks the entry, never a page of the index. Up to 0.4, a single enqueue took such page locks on a database with `PARAMETER_SNIFFING = OFF`, which is not SQL Server's default.

Changes of the public contract that an application of 0.4 may meet:

- New types: `IWorkBatchHandler`, `WorkEnqueueRequest`, `WorkOutcome` and `WorkOutcomeKindEnum`.
- New members: the `WorkWorker` constructor over an `IWorkBatchHandler`, `WorkWorkerOptions.BatchSize`, the list overload of `WorkTransaction.EnqueueAsync`, and `AddWorkBatchWorker`.
- `IWorkStore` has two new required members, `WriteOutcomesAsync` and `EnqueueManyAsync`, with no default. A class that implements it, such as a provider outside this repository, a decorator or a test double, no longer compiles until it has them. Built against 0.4 and not rebuilt, it fails with a `TypeLoadException`.
- The `WorkWorker` constructor over an `IWorkHandler` refuses a `BatchSize` above 1 with an `ArgumentException`.
- `WorkAttemptOutcomeEnum.Released` also covers an item released because a heartbeat refused the claim of another item of its batch.

The schema stays at version 2. There is no migration, and a rollback to 0.4 needs nothing in the database.

On MySQL, a batch enqueue needs the right CREATE TEMPORARY TABLES for the database user through which the application enqueues.

Every Moltaro.Work package of a process is updated together, as [Upgrading from 0.4](https://github.com/andrton/Moltaro.Work/blob/v0.5.0/docs/guide.md#upgrading-from-04) says.

The supported versions are those of 0.4.0, unchanged:

- .NET 10;
- PostgreSQL 15, SQL Server 2019 or Azure SQL Database, and MySQL 8.4, or later, tested on the images `postgres:15`, `mcr.microsoft.com/mssql/server:2019-latest` and `mysql:8.4`;
- Npgsql 10.0.0, Microsoft.Data.SqlClient 6.1.1 with System.Security.Cryptography.Pkcs 10.0.13, MySqlConnector 2.6.1 and the Microsoft.Extensions abstractions 10.0.0, or later;
- in a generic host, Moltaro.Signals.Hosting 0.1.0, which needs Microsoft.Extensions.Hosting.Abstractions 10.0.15.

## 0.4.0

What is new, on all three databases:

- The new gauge `moltaro.work.dead_items`, a `Gauge<long>` in `{item}` tagged with the queue like the others, reports at each look of a worker the number of dead items that its queue keeps, however long ago they died, those already reported to `HandleDeadAsync` included. It is exact up to 10,000; 10,001 means more than 10,000, as `WorkNextDue.MaxDeadItems` says. An item counts until a requeue, or an enqueue that revives a coalescing one, makes it wait again, or until retention deletes it after the queue's `DeadRetention`. The counter `moltaro.work.dead` counts the items as they die, so an item that died before the time range a query reads, or before the process that counted it restarted, shows only in the gauge. The look counts them in the statement it already sends, so no statement is added, but the count adds to the time of every look, up to 10,001 dead items: a look at a queue that keeps 20,000 dead items and nothing waiting took 4.2 ms on PostgreSQL, 6.7 ms on SQL Server and 4.5 ms on MySQL, against 1.6, 3.5 and 3.1 ms at an empty queue, on the machine of [Performance](https://github.com/andrton/Moltaro.Work/blob/v0.4.0/README.md#performance). A backlog of waiting items fills a worker's lanes, so a worker whose claims fill them looks about once per idle bound; dead items fill no lane, so a worker that keeps up with its queue counts them at every look: after each attempt or report that frees a lane when its last claim found nothing more, after each claim or take of reports that took fewer items than its free lanes, and after every batch of a delete pass, besides the look at each idle bound. See [Metrics](https://github.com/andrton/Moltaro.Work/blob/v0.4.0/docs/guide.md#metrics).

Changes of the public contract that an application of 0.3 may meet:

- `WorkNextDue`, which `IWorkStore.GetNextDueAsync` returns, has a new positional parameter, `DeadItems`, last, after `OldestDueAge`, and it is a `required` member. A class that implements `IWorkStore` and constructs `WorkNextDue`, such as a provider outside this repository or a test double, no longer compiles until it sets it, the queue's dead items counted up to the new constant `WorkNextDue.MaxDeadItems`, whichever way it builds the value: a positional construction or a deconstruction of the five values of 0.3 does not compile, and neither does `new WorkNextDue()` or an object initializer that does not set `DeadItems`; `default(WorkNextDue)` still compiles and holds 0 dead items, and a `with` expression keeps the `DeadItems` of the value it copies. An assembly built against 0.3 and not rebuilt fails with a `MissingMethodException` where it constructs or deconstructs `WorkNextDue` positionally, but one that builds it with an object initializer runs and leaves `DeadItems` at 0, so that its workers report `moltaro.work.dead_items` as 0 whatever the queue keeps. A decorator that passes on the `WorkNextDue` of the store it wraps needs no change.

The schema stays at version 2, so the upgrade is a package update, of every Moltaro.Work package of a process together: a provider of 0.3 beside the core of 0.4, which an update of `Moltaro.Work.Hosting` alone brings in, fails at each look of its workers. Processes of 0.3 and 0.4 work side by side, and a rollback goes to 0.3 with nothing to do in the database. Only the workers of 0.4 report `moltaro.work.dead_items`, as [Upgrading from 0.3](https://github.com/andrton/Moltaro.Work/blob/v0.4.0/docs/guide.md#upgrading-from-03) says.

The supported versions are those of 0.3.0, unchanged: .NET 10; PostgreSQL 15, SQL Server 2019 or Azure SQL Database, and MySQL 8.4, or later; Npgsql 10.0.0, Microsoft.Data.SqlClient 6.1.1 with System.Security.Cryptography.Pkcs 10.0.13, MySqlConnector 2.6.1 and the Microsoft.Extensions abstractions 10.0.0, or later; in a generic host, Moltaro.Signals.Hosting 0.1.0 needs Microsoft.Extensions.Hosting.Abstractions 10.0.15.

## 0.3.0

What is new, on all three databases:

- A handler can write in a transaction that the worker begins for its attempt. Under the new queue option `HandleInTransaction`, `false` by default and mirrored by `WorkQueue.HandleInTransaction`, that transaction runs on the store's database, at READ COMMITTED, and reaches the handler as the new `WorkItem.Transaction`, a `WorkTransaction` whose new members `DbTransaction` and `Connection` the handler writes through. Its writes in that transaction commit only together with the outcome of its attempt, and a holder whose lease was reclaimed commits none of them. It is for short, frequent items whose work is writes to the store's database. See [The handler's transaction](https://github.com/andrton/Moltaro.Work/blob/v0.3.0/docs/guide.md#the-handlers-transaction).
- `WorkClient.WakeAsync(queue)` wakes the workers of a queue without an enqueue: for work that a process which could not wake them committed, and once the application's signal client is connected again. It sends no statement to the database and returns the `SignalSetResult` of the set. See [Waking a queue without an enqueue](https://github.com/andrton/Moltaro.Work/blob/v0.3.0/docs/guide.md#waking-a-queue-without-an-enqueue).
- Each claim also says, in its round trip, when the queue's next waiting item falls due and whether a report of a dead item is due. A worker whose claim fills its lanes hands that due time on at that time, so the item waits neither for a lane of that worker nor for an idle bound, and the worker takes a due report on the next lane that an attempt frees. A worker that stops hands on a due time that it knows. No statement is added.

Changes of the public contract that an application of 0.2 may meet:

- `IWorkStore.BeginTransactionAsync` is new, and `CompleteAsync`, `RetryAsync`, `GiveUpAsync` and `ReleaseAsync` take a `DbTransaction?` first, `null` for a transaction of the store's own; the stores of the three providers change the same way. A class that implements `IWorkStore`, such as a provider outside this repository, a decorator or a test double, no longer compiles until it has them.
- `WorkClaimResult` has two new positional parameters, `UntilDue` and `ReportDue`, after `MoreClaimable`: a positional construction or deconstruction no longer compiles. A decorator passes both on, and a store that returns `null` and `false` gives up a busy worker's hand-on.
- `WorkItem`'s constructor has a new optional last parameter, `transaction`: source still compiles, but an assembly built against 0.2 is rebuilt.

The schema stays at version 2, so the upgrade is a package update. Processes of 0.2 and 0.3 work side by side, and a rollback goes to 0.2 with nothing to do in the database. A queue turns `HandleInTransaction` on once every process of the queue runs 0.3, as [Upgrading from 0.2](https://github.com/andrton/Moltaro.Work/blob/v0.3.0/docs/guide.md#upgrading-from-02) says.

The supported versions are those of 0.2.0, unchanged: .NET 10; PostgreSQL 15, SQL Server 2019 or Azure SQL Database, and MySQL 8.4, or later; Npgsql 10.0.0, Microsoft.Data.SqlClient 6.1.1 with System.Security.Cryptography.Pkcs 10.0.13, MySqlConnector 2.6.1 and the Microsoft.Extensions abstractions 10.0.0, or later; in a generic host, Moltaro.Signals.Hosting 0.1.0 needs Microsoft.Extensions.Hosting.Abstractions 10.0.15.

## 0.2.0

Two features, on all three databases:

- A handler can defer an item that cannot run yet: `WorkHandlerResult.Defer(delay)`, whose delay `WorkHandlerResult.Delay` returns, makes it due again after the delay, with its attempt given back, so a defer is no failure and never makes the item dead. The new counter `moltaro.work.deferrals` counts each deferral. See [Deferring an item](https://github.com/andrton/Moltaro.Work/blob/v0.2.0/docs/guide.md#deferring-an-item).
- Every item that becomes dead is reported to its handler's `HandleDeadAsync`, at least once, also one given up without running its handler after its worker crashed. A report that fails is taken again after its lease and raises `WorkWorker.Failed` with the item, and the hosting package writes the Warning `FailedReport`. [Reporting a dead item](https://github.com/andrton/Moltaro.Work/blob/v0.2.0/docs/guide.md#reporting-a-dead-item) says when no report comes.

Changes of the public contract that an application of 0.1 may meet:

- `IWorkStore.ReleaseAsync` takes a `TimeSpan delay`, and `TakeReportsAsync` and `CompleteReportAsync`, with the new type `WorkDeadReport`, are new: an application's class that implements `IWorkStore`, such as a decorator or a test double, no longer compiles until it has them.
- `WorkNextDue` has a new positional parameter, `UntilReport`, third, before `Depth`: a positional construction or deconstruction no longer compiles, or shifts its values where the types match.
- `WorkHandlerResultEnum.Defer` and `WorkAttemptOutcomeEnum.Deferred` are new: an `AttemptEnded` subscriber whose switch throws on an outcome it does not know now throws, and a subscriber that throws ends the worker's run.
- `WorkWorker.Failed` is also raised for a report that failed, with the new `WorkWorkerFailedEventArgs.Item` set to the dead item; `Item` is `null` for a statement that failed, as every `Failed` of 0.1 was. A subscriber that takes every `Failed` for a failure of the database also reports the application's own `HandleDeadAsync` failures that way.
- The hosting package writes a new log line, event 5 `FailedReport`, at Warning.
- `SchemaScript` of each store is gone: `GetSchemaScript(1)` returns its text, and `GetSchemaScript(2)` the step of version 2. `SchemaVersion` is 2.

Schema version 2 adds one table, `moltaro_work_report`, the pending reports of dead items. The workers of 0.2 refuse version 1, so a database of 0.1 is brought up first, then the workers follow:

1. Bring the database to version 2: `ApplySchemaAsync` of the store of 0.2 does it, or a migration tool applies the script of version 2, which `GetSchemaScript(2)` returns. It may run while the processes of 0.1 work. Where another role applies the script, the application's role needs the same rights on `moltaro_work_report` as on `moltaro_work_item`.
2. Deploy the processes of 0.2. An application that calls `ApplySchemaAsync` at its start makes both steps in one deployment.

The supported versions are those of 0.1.1, unchanged: .NET 10; PostgreSQL 15, SQL Server 2019 or Azure SQL Database, and MySQL 8.4, or later; Npgsql 10.0.0, Microsoft.Data.SqlClient 6.1.1 with System.Security.Cryptography.Pkcs 10.0.13, MySqlConnector 2.6.1 and the Microsoft.Extensions abstractions 10.0.0, or later; in a generic host, Moltaro.Signals.Hosting 0.1.0 needs Microsoft.Extensions.Hosting.Abstractions 10.0.15.

What to know at the upgrade, as [Upgrading from 0.1](https://github.com/andrton/Moltaro.Work/blob/v0.2.0/docs/guide.md#upgrading-from-01) and the [limitations](https://github.com/andrton/Moltaro.Work/blob/v0.2.0/docs/guide.md#limitations) say: nothing brings a schema down, so a rollback goes to 0.2 or later; an item that a worker of 0.1 gives up during the rollout, and one that was dead before the upgrade, are never reported; on MySQL, a call of 0.1 beside the upgrade, or an upgrade stopped halfway, may let 0.1 start on version 2 until the next `ApplySchemaAsync` of 0.2.

## 0.1.1

The packages work beside the drivers of a .NET 10 application on EF Core 10. Version 0.1.0 of `Moltaro.Work.PostgreSql` required Npgsql 11, which raises the Microsoft.Extensions abstractions to 11.0. Each dependency is a lower bound, so later versions keep working. The lowest supported versions:

- Npgsql 10.0.0;
- Microsoft.Data.SqlClient 6.1.1;
- MySqlConnector 2.6.1;
- the Microsoft.Extensions abstractions 10.0.0; in a generic host, Moltaro.Signals.Hosting 0.1.0 needs Microsoft.Extensions.Hosting.Abstractions 10.0.15.

`Moltaro.Work.SqlServer` also requires System.Security.Cryptography.Pkcs 10.0.13, above the security advisories of the version that Microsoft.Data.SqlClient 6.1 brings.

No change of the public API or of the schema.

## 0.1.0

The first release.
