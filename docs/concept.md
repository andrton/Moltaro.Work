# Moltaro.Work — concept

Status: agreed concept. [README.md](../README.md) says what works today.

## 1. Where it comes from

A business platform keeps its durable background work in its own database: jobs to run,
outbox messages to deliver, records to recompute, files to inspect, reminders that fall
due. Every feature that needs such work builds the same machinery again. In one platform of
a few dozen modules, a count found about forty hand-built queues and close to twenty
thousand lines of plumbing:
- each claims rows, leases them and fences their holder;
- each retries with a backoff and gives up after some attempts;
- each cleans up after itself.

The copies drift apart, and the differences are bugs:
- a queue that nobody wakes, so its new work waits for the next timer;
- a job that two workers process at once, because its lease has no heartbeat and its writes
  check only a status;
- one failing message that rolls back its whole batch, forever;
- a run that is retried without a limit;
- tables that nobody deletes from;
- retry state kept in memory and lost on restart.

Polling hides most of these, and costs a statement every few seconds on every queue while
nothing happens.

The observation behind this project: **all of that work has one of three shapes, and the
machinery is the same for all three.**
- An item may only say "this object needs attention", with no history.
- It may be one event that must be handled.
- It may be one run whose history someone reads later.

What differs is the handler. A library can own the rest, so that a feature declares its
work and writes its handler, and nothing else.

## 2. What it is

A .NET library for durable background work stored in the application's own relational
database.

- **A database-neutral core** keeps the rules: when an item may be claimed, how long its
  lease lasts, when it is retried, when it is given up, when it is deleted. It reaches the
  database only through ADO.NET (`DbConnection`, `DbTransaction`).
- **A provider package per database** holds the SQL of that database and the script of its
  schema. The first release ships providers for PostgreSQL, SQL Server and MySQL.
- **Enqueuing joins the caller's own transaction.** An item exists if and only if the
  business write that created it commits.
- **Workers** claim many items in one claim, run their handlers, one item or a batch of items
  per call, and complete, retry, defer or give up each item.
  They wake through [Moltaro.Signals](https://github.com/andrton/Moltaro.Signals) when new
  work is committed, and on their own at the earliest due time. There is no fixed polling
  interval.

It is not a message broker, a scheduler of cron expressions, a workflow engine or a
dashboard.

## 3. Semantics

### Terms

| Term | Meaning |
| --- | --- |
| Queue | A declared kind of work: its name, its shape, its handler and its policies |
| Item | One unit of work in a queue |
| Key | The identity of an item inside its queue, chosen by the application. Required for the coalescing shape; optional for the others, where it keeps a second item of that key out while one waits or is held |
| Scope | An optional second key of an item. At most one item per scope runs at a time |
| Due time | The earliest time an item may be claimed |
| Lease | The time a claimed item belongs to one worker |
| Fence | A token issued with each claim; every later write of that holder must present it |
| Attempt | One claim of an item |
| Batch | The items of one call of a batch handler; the bounded batches in which retention deletes are another use of the word |
| Handler's transaction | Under the queue's option `HandleInTransaction`, the transaction that the worker begins for an attempt: the handler writes and enqueues in it, and the worker writes the attempt's outcome in it, as its last statement, and commits it or rolls it back |
| Dead item | An item given up after its last attempt, kept with its reason |
| Report | The call of the queue's handler for a dead item, with the item and its reason: pending from the give-up that made the item dead until a call succeeds |
| Retention | How long finished and dead items are kept before they are deleted |

### Shapes

| Shape | One item per | Enqueue while one is waiting | Enqueue while one runs | After success |
| --- | --- | --- | --- | --- |
| **Coalescing** | Key | Nothing new; the due time becomes the earlier of the two while the item's attempts are at zero, and stays while it waits for a retry | The item runs once more after the current run | Deleted |
| **Log** | Enqueue, or key while active | A new item, or none while one with the same key is active | Same | Deleted |
| **Run** | Enqueue, or key while active | A new item, or none while one with the same key is active | Same | Kept with its outcome for its retention |

- A coalescing item carries no payload: its key names the object, and the handler reads its
  current state.
- An enqueue of a dead coalescing item revives it: the item is waiting again, with its
  attempts counted from zero.
- A log item and a run carry a payload that the application serializes.
- A key of a log item or a run keeps a second item of that key out while one waits or is held;
  afterwards the key is free. An item that has to be handled at most once, ever, needs the
  application's own unique row, written in the same transaction.
- A run keeps its status, attempts, outcome and times, so that an application can show its
  history.
- A deferred or released item keeps the attempts it had before its claim: the claim's attempt is
  given back.

### Rules

1. **Enqueue is transactional.** An item is written through the caller's connection and
   transaction, and exists only if that transaction commits.
2. **New work wakes a worker.** After the application commits the enqueuing transaction, it
   wakes the workers of the queues it enqueued into in one call, which sets each queue's
   signal through Moltaro.Signals, or the integration of its data access layer does. An
   application may also wake a queue without an enqueue, for work that another process
   committed. The library never commits or rolls back a transaction that the application
   began.
3. **Waiting is bounded without polling.** A worker waits for its queue's signal or until
   the earliest due time it knows, whichever comes first. When nothing is due it waits at
   most an idle bound, an option. That bound alone limits how long an item waits when the
   process that committed it died before setting the signal.
4. **A claim is exclusive.** A worker claims many due items in one claim. Each claimed item is
   leased to it and carries a new fence. Two workers never hold the same item.
5. **Every write of a holder is fenced.** Heartbeat, completion, retry, giving up and release
   succeed only with the item's current fence. A holder whose lease was lost and reclaimed
   cannot complete the item.
6. **A lease is kept alive while the handler runs**, by a heartbeat, for at most the worker's
   attempt timeout. An item whose lease ends without a completion becomes due again, and that
   counts as an attempt.
7. **Failure is retried, then given up.** A handler that fails, or asks for a retry, makes its
   item due again after a backoff. After the queue's attempt limit, or when the handler gives
   up, the item becomes dead, with its reason. A dead item can be put back by an explicit
   requeue. A handler whose item cannot run yet may defer it instead: the item is due again
   after the handler's delay, with the attempt given back, so a defer is no failure and never
   makes an item dead.
8. **Retry state lives in the item**, never in memory, so a restart loses nothing.
9. **At least once.** A handler may run more than once for an item, for example when its
   lease is lost after its effect. Handlers are written to be idempotent. The library never
   lets two holders complete the same item. Under the queue's option `HandleInTransaction`,
   the handler's writes in the transaction that the worker opens for its attempt commit only
   together with that attempt's outcome, which the fence refuses to a holder whose lease was
   reclaimed.
10. **Scope serializes.** In a queue that declares scopes, an item is not claimed while
    another item of its scope is held. A scope serializes; it does not order: an item waiting
    for a retry, or deferred, lets the next item of its scope run first.
11. **Nothing grows forever.** Every queue has a retention for finished items and one for
    dead items, and deletion runs in bounded batches.
12. **The database's clock decides.** Due times and lease ends are compared with the time of
    the database, so workers on machines with different clocks agree.
13. **A dead item is reported.** The give-up that makes an item dead writes its pending report
    in the same statement, and a worker of the queue calls the handler for it, on a lane beside
    attempts. At least once: a report that fails, or whose worker dies, is called again after
    its lease, until a call succeeds, the item is requeued or revived first, or retention
    deletes it. A coalescing item that its give-up revives is not dead, and is not reported.

Exactly-once execution, ordering across scopes and priorities are not provided.

## 4. Providers

A provider implements the store operations of the core for one database:
- enqueue, including the coalescing upsert;
- enqueue a batch of requests of any queues and shapes in one command, `EnqueueManyAsync`, with
  the effects of their single enqueues in request order, and lock its keys in key order, so that
  two such commands, or one and a write of the outcomes of a batch, never wait for each other in
  a cycle, though on MySQL at REPEATABLE READ or SERIALIZABLE the gap locks of its enqueues can
  still end one of them as a deadlock victim, which the caller retries;
- claim many items in one claim, and say in the same round trip, from the claim's now, when the
  queue's next waiting item falls due and whether a report is due;
- heartbeat;
- complete, retry, give up and release with a delay, all fenced; a give-up that makes an
  item dead writes its pending report;
- write the outcomes of a batch, any mix of them, in one command, each fenced on its own, and
  lock its items in key order, so that two such commands, or one and an enqueue of the batch's
  keys in key order, never wait for each other in a cycle;
- begin a transaction for a handler, under the queue's option `HandleInTransaction`, and run
  the fenced writes in it, or in a transaction of its own; a write in a transaction that the
  session has left fails;
- requeue;
- take the due reports of dead items, and complete a report;
- the earliest due time;
- apply the schema where it is missing or older;
- check the database: the schema's version and the settings the provider needs;
- delete expired items in a batch.

It ships the schema of the core's tables as a script per version, the first creating the tables
and each later one bringing the version before it up, and applies the scripts that a database
lacks; an application with a migration tool of its own applies the scripts with that tool
instead.

Every provider passes one conformance suite against a real database in CI, including its
concurrency cases:
- many workers claiming at once;
- a worker that dies holding an item;
- a holder that writes after its lease was reclaimed.

Each provider writes the best SQL of its database:
- the skip-locked claim (`FOR UPDATE SKIP LOCKED`, or `READPAST` in SQL Server);
- a claim in one round trip: one statement where the database has `RETURNING`, otherwise one
  batch or one command;
- a partial or filtered index where the database has one.

A provider names the isolation its database needs, for example READ COMMITTED SNAPSHOT
in SQL Server and READ COMMITTED in MySQL.

The scope rule and the fence use plain tables and unique constraints, never a database's
advisory locks, so that every provider can keep them.

## 5. Hosting

A hosting package registers queues, handlers and workers in a .NET generic host and
connects them to a Moltaro.Signals client or host. A worker runs a number of lanes per
queue, an option. It stops gracefully: claimed items are completed, deferred or released when
the host stops.

## 6. Decisions

| # | Decision | Why |
| --- | --- | --- |
| D1 | Work is stored in the application's own database and enqueued in its transaction, through ADO.NET | The item commits or rolls back with the write that created it; no outbox in front of the queue |
| D2 | Three shapes: coalescing, log and run, on one mechanism | They cover the work a platform has; the machinery is the same |
| D3 | At least once, with fencing; no exactly-once execution. Under the queue's option `HandleInTransaction`, a handler's writes in the transaction that the worker opens for its attempt commit only together with that attempt's outcome, and only while the attempt's claim holds the item | A handler may run again after a lost lease, and a general library cannot own a handler's effects outside its database. The writes in that database it can fence: the outcome is the last statement of the handler's transaction, so a holder whose lease was reclaimed rolls its writes back, and an item's completion commits with the writes of one attempt alone |
| D4 | The database's clock decides due times and leases | Workers on different machines agree without synchronized clocks |
| D5 | Retry state, attempt limit and dead items live in the item; requeue is explicit | A restart loses nothing, and a poison item stops retrying |
| D6 | Every queue has a retention, deleted in bounded batches | Nothing grows forever |
| D7 | Workers wake through Moltaro.Signals and at the earliest due time, with an idle bound; no fixed polling | New work starts at once and an idle database is left alone |
| D8 | A database-neutral core with a provider package per database: PostgreSQL, SQL Server and MySQL in the first release, held by one conformance suite | SQL has no standard claim, so neutrality means a provider per database; .NET applications on any of the three can use the library |
| D9 | No advisory locks; the scope rule and fences use tables and unique constraints | Every provider can keep them in the same way |
| D10 | The core's decisions are a pure component, tested deterministically with a fake clock | Correctness does not depend on a database to test |
| D11 | Each provider ships its schema as a script per version, each later one bringing the version before it up, and applies the scripts that a database lacks, where the schema is missing or older; an application may apply the scripts with its own migration tool instead | An application needs no code of its own to create or upgrade the tables, and the library imposes no migration framework |
| D12 | A hosting package for the .NET generic host | Registration in a few lines; the core stays free of hosting |
| D13 | .NET 10, Apache-2.0, a public GitHub repository, English documentation | The same as its sibling projects |
| D14 | Versions stay 0.x until a first production adopter runs on the library | Freedom to fix the design before promising compatibility |
| D15 | Packages on nuget.org, published by GitHub Actions from a version tag through Trusted Publishing; releases are regular versions | Free, no token to restore, no stored secret |
| D16 | KISS: the scope is durable background work; requests outside it are declined or noted as planned | The value is a small library a team can read and trust |
| D17 | Every dead item is reported to its queue's handler, at least once, from a pending report that the give-up writes in the database; a worker takes due reports as it claims items, without a backoff, a limit or a read API of its own | An application learns of every dead item, also one given up without running its handler or while no worker ran, and keeps its own records of failed work without reading the library's tables |
| D18 | A worker may hand up to `BatchSize` claimed items, a batch, to one call of a batch handler; it never waits to fill a batch, and never runs one under `HandleInTransaction`. Each item keeps its own lease, fence and result, and the outcomes of a batch are written in one command, each fenced on its own. A throw, or a result list that does not fit the items, fails every item of the batch, each with the backoff of its attempt: items that fail together share a backoff where their attempts match and may die together, as they may when their worker dies, so a handler isolates a bad item by returning a result for each. A batch enqueue writes many requests, of any queues and shapes, in one command, with the effects of the single enqueues in request order, though not their ids or claim order | One claim share, one call and one outcome command per item cost more than the work of many small items. The library cannot tell which item a throw belongs to, so it fails them all, and the attempt limit ends a batch that keeps failing. Likewise, one command per enqueued item costs more than its write when one change of an application needs many items, such as one for each consumer of the change |

## 7. Non-goals and possible later work

**Not provided:**
- a message broker or delivery of one item to many consumers;
- an enqueue outside the application's transaction: the application opens one and joins it;
- exactly-once execution: a handler may run more than once for an item. Under
  `HandleInTransaction` its writes in the worker's transaction commit only with its attempt's
  outcome, but its other effects, such as a mail it sends, may happen more than once;
- priorities and ordering across scopes;
- cron expressions;
- workflows and sagas;
- a dashboard;
- providers for databases other than the three;
- a provider for a non-relational store.

**Possibly later, only with a real consumer:**
- a provider for another database or for an in-memory durable store;
- an administration API for dead items beyond requeue.

Recurring work needs no feature of its own: it is a coalescing handler that enqueues its own key
with a delay, as sample 10 of `Moltaro.Work.Samples` shows.

## 8. Existing tools

| Tool | How Moltaro.Work differs |
| --- | --- |
| River (Go), Oban (Elixir), graphile-worker (Node.js) | The same idea, work kept in the application's own database, for .NET and on PostgreSQL, SQL Server and MySQL; these libraries were a source of ideas |
| Hangfire | An item is a row written in the application's ADO.NET transaction and run by the handler of its queue, not a serialized method call; a coalescing queue keeps one item per key; a worker wakes at its queue's signal or at the earliest due time |
| Quartz.NET | A queue of work items with due times, attempts and leases, not triggers; recurring work is a coalescing handler that enqueues its own key with a delay |
| Wolverine, MassTransit (SQL transport), DotNetCore.CAP | Work items, not messages: no broker, no delivery to many consumers, no inbox or outbox; a coalescing queue keeps one item per key |

## 9. Quality bar

**Tests:**
- every rule of section 3 has a deterministic test, of the pure component where .NET decides
  and of the conformance suite where SQL decides, and rule 12 is held by the review of the
  SQL;
- every provider passes the conformance suite on its real database in CI;
- no test sleeps; time is injected through `TimeProvider`.

**How each rule of section 3 is held.** "Policy" is the decision component, tested in
`Moltaro.Work.Tests/Policy`; "conformance" is the suite of `Moltaro.Work.TestSupport/Conformance`,
which each provider's test project runs on its real database.

| Rule | Held by |
| --- | --- |
| 1. Enqueue is transactional | Conformance, `EnqueueConformance`: after a rolled-back enqueue the same key is added again, after a committed one it coalesces; `BatchEnqueueConformance`: a batch in a rolled-back transaction leaves nothing, and a committed batch has the rows and the results of its single enqueues in request order; `ClaimsConformance`: a committed item is claimable |
| 2. New work wakes a worker | Conformance, `WorkerConformance`: a commit and its wake start the handler without moving a clock, and an item whose wake reached nobody starts after another client's wake of its queue without an enqueue; `EnqueueConformance`: the wake signals each queue enqueued into once; `BatchEnqueueTests`: so does the wake after a batch enqueue |
| 3. Waiting is bounded without polling | Policy, `WaitDeadlineTests` and `WaitStateTests`: the wait is the shorter of the next due time and the idle bound; conformance, `WorkerConformance`: no statement while idle, none for a locked due item, two workers share a burst, and a due time that a claim which fills the lanes leaves is handed on at that time once, also by a worker that a hand-on woke and by one that stops; `RetriesConformance` and `DeferConformance`: so is a retry's or a defer's due time after an item that fills the lane; `ClaimsConformance` and `ScopesConformance`: a claim says the next due time |
| 4. A claim is exclusive | Conformance, `ClaimsConformance`: many claimers at once never return one item twice |
| 5. Every write of a holder is fenced | Conformance, `ClaimsConformance` and `RetriesConformance`: every write with a reclaimed fence is refused; `HandlerTransactionConformance`: so is every result written in the handler's transaction, also after the session left it; `BatchOutcomesConformance`: an outcome of a batch whose claim was reclaimed is refused and the others are written, each kind as its single write, and two outcome commands, or one and a caller's enqueue of its keys in key order, both commit |
| 6. A lease is kept alive while the handler runs | Conformance, `ClaimsConformance`: a heartbeat moves the lease, and an ended lease makes the item claimable and counts the attempt; `WorkerConformance`: heartbeats keep the item of a long handler until its attempt timeout; `BatchWorkerConformance`: one heartbeat renews the leases of a batch, and a lease of a batch that ended or was refused cancels its call; policy, `LeasePolicyTests`: the lease's end |
| 7. Failure is retried, then given up | Policy, `AttemptPolicyTests`: the delay of each attempt, giving up after the limit, a defer at any attempt, and which claims of a batch a stop or a refusal releases; `BatchWorkerTests`: a failed batch fails every item with the backoff of its own attempt; conformance, `RetriesConformance`: retry, dead with its reason, requeue; `DeferConformance`: a defer gives its attempt back and never makes an item dead |
| 8. Retry state lives in the item | Conformance, `RetriesConformance`: a new store and a new worker continue the attempts |
| 9. At least once | Conformance, `ClaimsConformance`: of two holders of one item, only the current one completes it; `HandlerTransactionConformance`: the handler's writes in its transaction commit with each outcome of its attempt, and are rolled back with a refused one, a failure and a throw; policy, `AttemptPolicyTests`: the outcome is written in the handler's transaction only after a result |
| 10. Scope serializes | Conformance, `ScopesConformance`: no claim while an item of the scope is held, also under concurrent claimers; `BatchWorkerConformance`: a claim of free lanes times the batch size still takes one item per scope |
| 11. Nothing grows forever | Conformance, `RetentionConformance`: bounded batches, never an item that is not finished or dead; policy, `WaitDeadlineTests`: the wait includes the next expiry |
| 12. The database's clock decides | The review of the SQL: every comparison of a due time or a lease end uses the database's time function, and no provider sends a time of the worker |
| 13. A dead item is reported | Conformance, `DeadReportsConformance`: each way an item dies is reported with its reason, again after a failed call or a crash, never twice within a lease, never for a revived item, and a stale report is dropped; a claim says whether a report is due, and such a report takes its turn on the next lane that an attempt frees; policy, `WaitDeadlineTests` and `WaitStateTests`: the wait includes the next report |

**Performance targets.** A target that is exact is asserted by a test; a time is measured by a
measurement program, never by a gating test:
- an item that falls due starts within one second (measured);
- new work starts within a wake-up (measured);
- statements per processed item, for a claim and the outcomes of its items, are the same on every
  provider (asserted);
- a batch of up to 50 items costs one claim and one outcome command, and its leases one heartbeat
  per interval (asserted);
- a batch enqueue of up to 1,000 requests costs one command (asserted);
- an idle queue sends no statement between its due times (asserted).

**Observability.** `System.Diagnostics.Metrics` per queue:
- depth;
- the age of the oldest due item;
- the number of dead items a queue keeps, exact up to 10,000; 10,001 means more than 10,000;
- claims, completions, retries, deferrals and the items that die.
