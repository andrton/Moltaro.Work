# Storage

**Schema version 2.** This document says what the provider contract does to the items of a queue,
what the tables of the schema mean, and what each database needs.

The schema is part of the public contract, and an application may read its tables. The provider's
store creates the tables where they are missing and brings an older version up, or the application
does so with the provider's scripts and its own migration tool.

## The provider contract

`IWorkStore` is implemented once per database by a provider package. Every method may be called
concurrently.

- **Transactions.**
  - An enqueue, single or a batch, runs on the caller's connection, inside the caller's
    transaction, at its isolation.
  - `BeginTransactionAsync` opens a connection of the store's own and begins a transaction on it
    at READ COMMITTED, for an attempt of a queue whose `HandleInTransaction` is on. It hands both
    over: the worker commits the transaction or disposes it uncommitted, and then disposes the
    connection.
  - A completion, a retry, a give-up and a release run in the transaction they are given, one that
    `BeginTransactionAsync` of the same store began, which they leave uncommitted. Given none, they
    run in a transaction of the store's own, as
    [a fenced write in a given transaction](#a-fenced-write-in-a-given-transaction) says.
  - The outcomes of a batch, `WriteOutcomesAsync`, run in a transaction of the store's own, always.
  - `ApplySchemaAsync` applies the schema as its provider states, in the section of its database
    below.
  - Every other operation runs on a connection and in a transaction of the store's own, at the
    isolation the provider names.
- **Time.** Every time is the database's. Due times, lease ends and retention are compared with the
  database's clock, and no operation takes an instant from the caller.
  - An enqueue takes a delay, counted from the database's now, where `null` or zero means at once.
    "Now plus the enqueue's delay" below is the due time it asks for.
  - A retry takes a delay too, the backoff of its attempt, and so does a release: zero at a
    worker's stop, the handler's delay for a defer.
- **The fence.** A fenced write — heartbeat, complete, retry, give up, release, and each outcome of
  a batch — applies only to an item that is held with the claim's fence: held, and its fence is the
  one the claim was given. Otherwise it writes nothing and reports the refusal: `false`, the claim
  among those `HeartbeatAsync` refused, or `false` at the outcome's position.
- **Errors.** A failure of the database reaches the caller as the driver's `DbException`, through
  the task.
  - After a database error that ends the enqueue, the transaction is as its database leaves it:
    rolled back, aborted, or with that statement alone undone.
  - The provider retries neither that statement nor the transaction. Inside its statement it may
    handle one error itself: the duplicate key that a concurrent enqueue of the same key causes once
    that enqueue committed. It takes that as an enqueue into that item.
  - Each provider documents which errors its enqueue can raise at which isolation.
  - The caller rolls its transaction back and retries it, as for any write.
  - A refusal of a requeue is a status, never a unique violation.
- **Cancellation.** Once the token of an operation is cancelled, the task ends cancelled, and a
  requeue that committed completes with its status, as `IWorkStore` states for every store. The
  SQL Server and MySQL stores also end it cancelled where their driver reports the cancellation as
  a failure of its own, with the driver's exception as its inner one. Their sections name those
  forms.
- **Database requests.** A request is a command sent by the driver or a separately sent
  transaction boundary. A batch can contain several statements. A connection reset is
  outside the count. MySqlConnector normally sends a separate reset on each pool checkout.
  - A claim and a standalone outcome each take one request, including their scheduling data.
    A short isolated item and a full batch each cost two requests in a running worker.
    This excludes enqueue, handler work, heartbeats, reports and scheduled maintenance.
  - PostgreSQL executes each command as an implicit transaction up to the driver's Sync.
    The command sets `transaction_isolation` to READ COMMITTED before its first query.
    PostgreSQL resets it from the session default at the start of each transaction.
    A scoped claim also turns off JIT for that transaction with `set_config`.
    An outcome reads the queue after its write so the read sees its own changes.
  - SQL Server and MySQL run multi-statement operations with transaction control inside
    the batch. Locks on candidates, keys and scopes must survive until all writes succeed.
    The client consumes the commit response before reporting an outcome. A failed batch
    is rolled back before returning the connection to the pool.
  - Requeue must allow cancellation while waiting for a key yet return its status once
    committed. It therefore commits separately without the cancellation token. Schema
    application and handler transactions retain their own transaction boundaries.
  - A write in a supplied transaction never starts or commits a transaction.
    A batch enqueue sends one command in the caller's transaction.
- **Bounds.** A provider may rely on these:
  - a claim is asked for 1 to 1,000 items, the free lanes of a worker times its
    `WorkWorkerOptions.BatchSize`;
  - a take is asked for 1 to 1,000 reports, one per free lane;
  - a heartbeat gets at most 1,000 claims, as many as a worker holds: `Lanes` × `BatchSize` at
    most, which its options keep at 1,000;
  - a write of outcomes gets 1 to 1,000, the claims of one batch, all of one queue, each named
    once;
  - a batch enqueue gets 1 to 1,000 requests, of any queues and shapes, a key perhaps more than
    once.

What each operation does to an item and to the report of a dead item, all times by the database's
clock:

| Operation | Applies to | Effect |
| --- | --- | --- |
| Enqueue | No row with that active key | A waiting row; `due_at` now plus the enqueue's delay |
| | Coalescing, waiting | `due_at` the earlier of `due_at` and now plus the enqueue's delay, unless it waits for a retry (attempts above zero) |
| | Coalescing, held | `again_due_at` the earlier of `again_due_at` and now plus the enqueue's delay |
| | Coalescing, dead | Waiting, `due_at` now plus the enqueue's delay, `attempts` 0, the reason kept |
| | Log or run, active key | Nothing, and the payload is dropped; the active row stays locked until the caller's transaction ends; `KeyActive` |
| Batch enqueue | Each request | As the single enqueues of the requests, one after another in request order; one result per request, in their order |
| Claim | Waiting with `due_at` reached, or held with `lease_until` reached | Held; `fence` and `attempts` plus one; `lease_until` now plus the lease; `claimed_at` now; at most one item per scope, with its scope row |
| Heartbeat | Held, with the claim's fence | `lease_until` now plus the lease |
| Complete | Held, with the claim's fence | Coalescing: deleted, or waiting at `again_due_at` with `attempts` 0; log: deleted; run: finished |
| Retry | Held, with the claim's fence | Waiting at now plus the retry's delay, the backoff, with the reason |
| Give up | Held, with the claim's fence | Dead with the reason, and its pending report added, due now with the claim's fence, or the stale report of an earlier death replaced; a coalescing item with a mark is revived at once, as by an enqueue: waiting at `again_due_at`, `attempts` 0, the reason kept, and gets no report |
| Release | Held, with the claim's fence | Waiting at now plus the release's delay, with the attempts it had before the claim; a mark stays, as with a retry, and so does the reason. A worker releases at its stop with no delay, and writes a handler's defer as a release with the handler's delay |
| Write outcomes | Each outcome's item, held with its claim's fence | Each outcome as the single write of its kind: complete, retry, give up or release, with its delay and its reason, the give-up's report included. An outcome whose item is not held with its fence is refused alone, and the others are written. One flag per outcome, in their order |
| Requeue | Dead | Waiting at now, `attempts` 0, the reason kept |
| Delete expired | Finished, at or after `finished_at` plus the queue's finished retention; dead, at or after `finished_at` plus its dead retention | Deleted, at most the batch, the oldest `finished_at` first whichever the state; an item that another transaction locks is skipped |
| Take reports | A pending report of the queue with `due_at` reached | Live, its item dead with the report's fence: `due_at` now plus the lease, and returned; stale: deleted. At most the count, the earliest `due_at` first; a report that another transaction locks is skipped |
| Complete report | A pending report, with the report's fence | Deleted |

A fenced write that ends a hold also deletes the item's scope row. A finished or dead log or run
item gives up its `active_key`, on MySQL its rows of the active keys, so its key is free again.

**Results.** An enqueue reports:
- `Added` when an item became waiting that was neither waiting nor held;
- `Coalesced` with the id of the coalescing item that absorbed it;
- `KeyActive` with the id of the active log or run item that has its key.

A requeue reports `NotDead` when the queue has no dead item with that id, and `KeyActive` when a
dead log or run item's key belongs to an active item.

**The claim.** A claim takes first the held items whose lease ended, by `lease_until`, then the
waiting items by `due_at` and `id`. It reports its claims, at most its count, and whether it found
a claimable item beyond those it took.

It knows that from its own statement. It reads one claimable item more than its count, skipping
locked rows, and takes its count. The row it read and did not take stays locked until the claim's
transaction ends.

In the same round trip it says, from its own now:
- how long until the queue's earliest waiting item that was not due then falls due,
  `WorkClaimResult.UntilDue`;
- the delay until the earliest pending report, including stale reports,
  `WorkClaimResult.UntilReport`. A zero delay sets `ReportDue`.

It reads both without a lock and waits for no transaction:
- the first waiting item after its now, in the order of the due time, with the filter of the next
  claimable time. In a scoped queue that filter leaves out an item whose scope is held once the
  claim ended, the scopes that this claim took included;
- the first of the queue's pending reports.

It never counts a due item that it did not take, beyond its count or locked by another
transaction, nor the end of a lease.

**The heartbeat.** A heartbeat reports the claims it renewed and the claims it refused, whose item
is not held with the claim's fence or is gone. It skips a row that another transaction locks,
usually a caller's enqueue of its key, so that it delays no other claim. It reports that claim in
neither list.

**The fenced writes.** A completion, a retry, a give-up and a release, unlike a heartbeat, wait for
a lock that another transaction holds on the item's row, and decide by the item as that transaction
left it. They keep or apply the mark of an
enqueue that commits, and are never refused with the current fence.

**The delete of expired items.** Like a heartbeat, it skips an item that another transaction locks,
such as a requeue or an enqueue that revives a dead coalescing item. So it waits for no transaction
and deletes nothing that one may change: it deletes fewer, or none. It judges each item it locked
by its state and `finished_at` as they are then.

**Waits on a key.** An enqueue of a log or run key that an uncommitted enqueue of another
transaction added waits for that transaction. A requeue of a dead log or run item waits in the same
way. Each reports `KeyActive` once that transaction committed.

**Scoped claims.** In a scoped queue a claim takes at most one item per scope, and none whose scope
has a row. Before it counts, it leaves out the waiting items of a held scope, and all but the first
of a free one. So they never fill its count, and the claim reports more only for an item that a
larger count would have taken.
- A held item whose lease ended is claimed again with the scope row that names it.
- Items without a scope are not serialized.
- A queue that is not scoped ignores the scopes of its items, which a process that declared it
  scoped may have added. Its claim serializes none of them, and its next claimable time counts
  each.
- Claims insert their scope rows in the order of the scope, so that two claims never wait for each
  other's rows in a cycle. Of two claims that race for one free scope, the one whose row came
  second leaves its item out, never with a unique violation, and takes fewer.
- A due item that another transaction locks holds back the other items of its scope, until that
  transaction ends. No claim takes them, and the next claimable time still counts the locked item.

What a scoped claim reads:
- It reads the due waiting items in the order of their due time until it has its count and one
  more. So it reads each due item it passes over, of a held scope or behind an earlier due item of
  its scope. Where many items of one scope fall due before those of other scopes, a claim reads
  each of them.
- The claim's next due time, and the next claimable time of `GetNextDueAsync`, read the waiting
  items in the same order up to the first whose scope has no row. So each reads each later waiting
  item of a held scope that falls due before the first item of a free scope.
- The next claimable time's count of the waiting items, which the gauges report, still grows with
  them.

The measurement program, `src/Moltaro.Work.Measurements`, measures on each database:
- one scoped claim of 20 over a backlog of 100,000 due items in 1,000 scopes;
- where that claim takes 100 ms or less, the drain of 20,000 items of that backlog beside the
  drain of 20,000 items of a backlog of 100,000 without a scope.

[`README.md`](../README.md#performance) gives the figures.

**Reports.** A pending report of a dead item is:
- live while its item is dead with the report's fence, the fence of the claim whose give-up made
  it dead;
- stale once the item was requeued, revived, or deleted by retention, which write nothing to the
  report table.

A take locks up to its count of the queue's due reports, the earliest first, skipping those that
another transaction locks, and no item. A later statement of the same round trip reads their items
as the latest commit left them. So a take never judges a report by an item older than the report
it locked.
- It returns each live report with the item as its last claim took it and the item's reason. It
  moves the report's due time to the database's now plus the take's lease, so that no other take
  returns it before then.
- It deletes each stale one, so it may return fewer than its count while more are due.

A completion deletes the report while it has the report's fence. It returns `false`, writing
nothing, once another taker completed it or a later death of the item replaced it.

**The outcomes of a batch.** `WriteOutcomesAsync` writes the outcomes of the claims of one batch,
in any mix of kinds. It writes them in one command, in a transaction of the store's own. It returns
a `WorkOutcomeResult`. Its `Written` flags follow input order. Its `UntilDue` includes
waiting items made eligible by this command, including a marked key or a released scope.
Zero means due now and null means none. `ReportDue` includes new dead reports. This read
omits the gauges and expiry scan. A single item uses the same operation outside a handler transaction.

For one `Complete`, all three providers use the same fenced write as `CompleteAsync`,
then read the queue in the same command and transaction. The first result is the
write's success flag. The second gives the next due time and report status, even
when the fence refused the write. Other outcomes use the batch formats below.

Each outcome is written as its single write is, and judged by the item as the latest commit left
it:
- it waits for a transaction that locks the item, as the single writes do;
- it keeps or applies the mark of an enqueue that committed;
- it is never refused with the current fence.

A command that fails writes none of them, and the worker leaves every item of the batch to its
lease. The store does not retry the command, as it retries no single fenced write. The lock order
below keeps the library's own writes from deadlocking each other. A deadlock comes from a caller's
transaction, as the guide's [Lock order](guide.md#lock-order) says.

**The batch enqueue.** `EnqueueManyAsync` writes up to 1,000 requests in one command, in the
caller's transaction. Its effects are those of their single enqueues in request order, and it
returns their results in that order.

A provider folds the requests of one key into the write of the first, its lead. That leaves the
item as the single enqueues would:
- The lead decides whether an item is added, with its scope and its payload, or whether it revives
  a dead coalescing item.
- A later request enqueues into that item as a second single enqueue would. For a coalescing key
  that brings only the earliest of the due times. For a log or run key it changes nothing and gets
  `KeyActive`.

So the lead writes the earliest due time of a coalescing key's requests, and no statement writes a
row twice.

Each result names its request by a position that the command returns, never by the order in which
rows come back.

A command that fails reaches the caller as a single enqueue's error does, and the caller rolls
back. Where the database undid the failed statement alone, the command's other writes stand until
then.

**Lock order.** A give-up locks the item, then its report. A take locks reports and no item. So:
- a give-up that replaces a stale report that a take has locked waits for that take. The take
  reads the item as still held and deletes the report, and then the give-up adds the new one;
- a take skips a report that a give-up holds;
- no two operations wait for each other in a cycle.

A write of outcomes locks in an order that its SQL takes, never its input's:
1. the items with a key, in key order: the order of the provider's index of the active keys under
   its binary collation;
2. then the items without a key, in id order;
3. after every item, the scope rows and the reports of the items it wrote, in an order that no
   other statement of the library inverts.

Key order is code point order on PostgreSQL and MySQL. On SQL Server it is UTF-16 code unit order,
the order of `StringComparer.Ordinal`. The two differ only where U+E000–U+FFFF meet a character
outside the Basic Multilingual Plane. Such a character sorts after them on PostgreSQL and MySQL,
and before them on SQL Server.

Each provider locks a key through the protocol by which its single writes lock it:
- PostgreSQL locks the item's row.
- SQL Server locks the key's entry in the unique index of the active keys, and then the row.
- MySQL locks the key's row in `moltaro_work_active_key`, the row of `moltaro_work_key_item` that
  names the item, and then the item's row.

So two writes of outcomes over shared items never wait for each other in a cycle. Neither do a
write of outcomes and a caller's transaction that enqueues the batch's keys in key order. A single
write locks one item, and a heartbeat, a claim and a delete of expired items skip a row that
another transaction locks.

A caller's transaction that enqueues several keys of a held batch out of key order can deadlock
with the write of its outcomes. The database ends one of them, and an ended write of outcomes
writes nothing.

The batch enqueue locks in key order too, which its SQL computes. That is the order of the queue
and the key under the provider's index of the active keys and its binary collation. Within it:
- the requests of one key come in request order;
- the requests without a key add new rows and lock nothing that exists. They come in an order of
  the provider's.

Because it writes in key order, and locks each key through the protocol of its single enqueue:
- the ids of new items, and their claim order, need not follow the request order;
- two batch enqueues over shared keys never wait for each other in a cycle, and neither do a batch
  enqueue and a write of outcomes. On MySQL at REPEATABLE READ or SERIALIZABLE, the gap locks that
  "The enqueue" of [MySQL](#mysql) describes can still end one of them as a deadlock victim
  (1213), which the caller retries.

A caller's transaction that locks the same keys in another order, such as by single enqueues out
of key order, can deadlock with the batch enqueue, as with another transaction's single enqueues.

Three operations change neither an item nor a report.

**`ApplySchemaAsync`** brings the schema to the version that the store needs where it is missing or
older, through the step of each version it lacks, in order.
- It changes nothing where that version is in place.
- It fails with `InvalidOperationException`, naming both versions, where another version is found.
- The application calls it, usually once at its start, before a worker runs. The core never does.
- Calls at once all end with one version row, the one the store needs, one perhaps waiting for
  another, without an advisory lock.
- It needs the rights to create tables. An application whose database user lacks them applies the
  scripts with its own migration tool.
- It does not check the database's settings.

**`CheckDatabaseAsync`** checks the schema version and the settings the provider needs, and names in
its `InvalidOperationException` what it found. For a missing or an earlier version it says how to
bring the database up.

**`GetNextDueAsync`** returns three durations from the database's now:
- until an item may be claimed: zero once a lease has ended, and never the time until a lease
  ends. In a scoped queue it leaves out a waiting item whose scope is held, so that it does not
  hide the later due times of the other scopes;
- until an item is expired, a finished run by the finished retention and a dead item by the dead
  retention;
- until the queue's next pending report may be taken: zero once one is due, a stale one included,
  and none while none is pending.

The same statement returns what the worker's gauges report:
- the number of the queue's waiting items, due or not;
- the time since the due time of the earliest of them that is due, none when no waiting item is
  due;
- the number of the queue's dead items, each one until a requeue or a revive makes it wait again
  or retention deletes it. It is exact up to 10,000, and 10,001 means more than 10,000.

The statement counts at most `WorkNextDue.MaxDeadItems`, 10,001, of the dead items, through the
range of their state in an index, so that a pile of them costs no more than that. It counts the
waiting items, and the dead items up to that bound, so its cost grows with them.

The worker samples the gauges as it establishes its first idle wait, at idle bounds and
after each retention batch. A worker that fills all lanes at startup postpones
the first sample until the first idle bound. Ordinary claims and outcomes do no counts.

### A fenced write in a given transaction

Under the queue's option `HandleInTransaction`, the worker begins a transaction for each attempt
through `BeginTransactionAsync`. The handler writes and enqueues in it. The worker writes the
attempt's outcome in it, a completion, a retry, a give-up or a release, as its last statement, and
commits it.

The write is the same as in a transaction of the store's own:
- the fence;
- the wait for a transaction that locks the item's row;
- the effect on the item;
- one command;
- the database's time of the statement, not of the transaction's start.

It is the transaction's only statement that locks the item's row, unless the handler enqueued into
its own item.

Refused, it writes nothing, and the worker rolls the transaction back with the handler's writes.
So a holder whose lease was reclaimed commits none of its writes in that transaction.

A transaction whose connection is not of the store's database gives `ArgumentException`, as an
enqueue's does.

The write fails, sending at most its one command and changing no row, when the session is no
longer in the transaction:
- after a commit or a rollback by the handler;
- after the server ended the session;
- on SQL Server, after a caught error that rolled the whole transaction back, such as a deadlock;
- on MySQL, after a deadlock or a statement that commits implicitly.

On SQL Server it also fails in a nested transaction that the handler began, in which the worker's
commit would commit nothing.

Otherwise SqlClient and MySqlConnector would run it in autocommit, and on MySQL a holder whose
lease was reclaimed would write through the fence. The section of each database says how its
provider sees it.

The handler's own writes after its transaction ended run in autocommit and commit at once, outside
the fence, also for a holder whose lease was reclaimed. The exception is, on SQL Server, the writes
after a `BEGIN TRANSACTION` of the handler's own, which never commit and keep their locks, as
[its section](#sql-server) says. The store does not see them, and the outcome's write still fails.

A handler that commits and then begins again may pass that check: on PostgreSQL through Npgsql's
API or in SQL, and on MySQL in SQL. Its outcome is then written in the new transaction, and its
writes before that commit committed without the fence. The handler's rule forbids it, and
[the guide's limitations](guide.md#limitations) state it.

## What waiting costs

`WorkWorker.RunAsync` states what a worker guarantees. This section names each case in which a
worker sends statements while nothing is due, beyond the look at each idle bound, and what each
costs. A worker sends no statement while it waits; an idle one looks once per idle bound.

- **A delayed enqueue** does not signal a queue at commit while its earliest work
  is still in the future. The built-in providers also return a remaining delay for a waiting
  key that may already be due. This travels in the enqueue response and leaves the public
  result's status, item id and equality unchanged. A custom store returning just those two
  fields uses the requested delay. A delayed signal from another client can cost one empty
  claim at the deadline if another worker has already taken the item.
- **A short or empty claim** already carries the next future due time and report deadline.
  A due item skipped because it is locked does not cause a loop. A wake for nothing costs
  one claim. The first free lane at startup also establishes the retention and gauge schedule.
- **An outcome** supplies the next due time. The worker keeps the earliest deadline it
  learns from concurrent lanes. If the last claim found more work it claims again.
  A fenced write in a handler transaction can also free a scope or a marked key. A
  worker of such a queue claims again after that transaction.
- **A due time that a claim found.**
  - Each claim reads, without a lock, two index entries more: the first waiting item after its now
    and the first of the queue's pending reports.
  - A scoped claim also reads each later waiting item of a held scope that falls due before the
    first item of a free scope, with a seek of the scope rows for each.
  - A worker whose claim fills its lanes hands that due time on once, at that time, while no lane
    is free: a set, no statement. For a batch worker that is a claim that returns its free lanes ×
    `BatchSize` items.
  - When another worker took the item first, that wake costs the woken worker a claim
    that finds nothing. That happens at most once per busy worker that found that time.
  - An item that waits behind a due item of its scope that the claim did not take is counted. The
    claim did not take that due item because a transaction locks it, another claim takes it or it
    lies beyond the claim's count. The waiting item's time costs one hand-on, and the woken worker
    a claim that finds nothing, besides what that due item costs already. The next claim
    does not count it again, because it is due then.
- **A stop.** A stopping worker claims nothing. So it hands on, once, what its last writes made
  claimable and a due time that it knows, such as that of a delayed item whose wake reached only
  it.
  - A hand-on for nothing costs another worker a claim, once per stop.
  - A worker that ended no attempt since its last claim and knows no due time sets nothing.
  - A worker that releases items at its stop hands on after each release, once per batch for a
    batch handler.
- **Reports.** A worker with a free lane takes reports at the look's next report. It also takes on
  a lane that an attempt freed, once that time is reached or a claim found a report due, before it
  claims.
  - A lane freed by a report claims first, giving items their turn. The claim also
    discovers the next report, including a failed report whose lease has yet to end.
  - A report due when the worker starts, or left by another worker, takes its turn on the next lane
    that an attempt frees after a claim or a look found it. One that only a busy worker's claim
    found waits for a lane of that worker, or for another worker's look at its idle bound.
  - A give-up of the worker is followed by a take, also for a coalescing item that its give-up
    revived, which has no report. That take finds nothing, one take more than the end of another
    attempt costs.
  - A failed report becomes eligible again at its lease end. A worker can also learn
    this deadline from a claim or a look. A take that returns nothing waits for the idle
    bound unless another attempt or a busy claim brings news of a report.
  - While a transaction keeps a due report locked, each claim says it is due. So a worker whose
    claims keep filling its lanes sends a take that finds nothing on each lane that an attempt
    frees, until that transaction ends.
  - A report that a claim said was due and that another worker took first costs one such take.
  - Stale reports, which requeues and revivals leave behind while reports keep failing, are deleted
    by takes, at most the free lanes per take. A take that finds only stale ones returns nothing.
    So such a backlog delays the live reports behind it, and drains:
    - at about the free lanes per idle bound in a queue whose workers wait;
    - with a take on each lane that an attempt frees in one whose claims keep the lanes full.
- **Deletes.**
  - After a full batch and the look that follows it, the next comes at that look's expiry, after a
    claim due at the same time.
  - After a delete that took fewer than its batch, none included, the next comes no sooner than an
    idle bound after the look that followed it. The rows left expire one at a time, or are locked
    by a requeue, an enqueue that revives one, or another worker's delete.
  - So an expired item that a transaction keeps locked costs one delete and one look per idle
    bound. An expiry that comes meanwhile, of another item too, waits until then.
  - While a transaction keeps a due item locked, each batch also costs a claim, or a
    hand-on while no lane is free.

## The schema, version 2

The schema has the same four tables in every database, and on MySQL two tables of the active keys
besides. The provider's scripts create them in the connection's default schema:
`ApplySchemaAsync` applies them where they are missing or older, or the application applies them
with its own migration tool.

The scripts are the one text of the schema. The section of each database below links them, and
this document says what they mean.

`moltaro_work_item` holds the items of every queue:

| Column | Meaning |
| --- | --- |
| `id` | The item's id, assigned by the database. With `fence` it names one claim, which never repeats |
| `queue` | The name of the item's queue |
| `state` | 1 waiting, 2 held, 3 finished, 4 dead. A coalescing item is never finished: it is deleted |
| `item_key` | The item's key; `NULL` for a log or run item without one |
| `active_key` | Reserves the key. For a coalescing item it is `item_key` in every state, one row per key; for a log or run item it is `item_key` while waiting or held and `NULL` otherwise. Its unique index is the one mechanism of "one per key". MySQL has no such column: its tables of the active keys hold the same, as its section says |
| `scope` | The item's scope, or `NULL` |
| `payload` | The payload of a log or run item, as text; `NULL` for a coalescing item |
| `due_at` | When a waiting item may be claimed |
| `again_due_at` | The mark "run again" of a coalescing item: the earliest due time that an enqueue asked for while the item was held. A retry or a release keeps it, so a waiting item can carry it too |
| `lease_until` | When a held item's lease ends; set exactly while the item is held |
| `fence` | Grows by one with every claim and is never reset |
| `attempts` | The claims since the item was added, revived or requeued, less those a release or a defer gave back |
| `enqueued_at` | When the enqueue added the item |
| `claimed_at` | When the item was last claimed |
| `finished_at` | When the item finished or died; set exactly for those two states |
| `reason` | The last failure |

Each of its indexes is built for one operation:
- the unique index on `queue` and `active_key`, where `active_key` is set, for one item per key,
  which MySQL has not;
- the waiting items of a queue in the order of `due_at` and `id`, for claims;
- the waiting items of each scope of a queue in the order of `due_at` and `id`, for the claim of a
  scoped queue, which checks with one seek that no earlier due item of an item's scope waits;
- the held items of a queue by `lease_until`, for leases that ended;
- the finished and dead items of a queue by `state` and `finished_at`, for retention. So the
  finished and the dead items each have a range of their own under the retention of their state,
  which also serves the count of the dead items that `GetNextDueAsync` returns.

`moltaro_work_scope` has a row exactly while an item of a scope is held, with `queue`, `scope` and
the held item's `item_id`. Its primary key on `queue` and `scope` is the scope rule, kept without
advisory locks.

`moltaro_work_report` has a row exactly while the report of a dead item is pending. The give-up
that made the item dead adds it, and the completion of the report, or a take that finds it stale,
deletes it. A row stands for the pending report of one dead item:

| Column | Meaning |
| --- | --- |
| `item_id` | The dead item's id, the primary key. No foreign key, so that retention deletes the item alone |
| `queue` | The item's queue |
| `fence` | The fence of the claim whose give-up made the item dead |
| `due_at` | When the report may be taken: the give-up's now, then a take's now plus its lease |

Its columns have the types and collations of the same columns of `moltaro_work_item`, and its
index on `queue` and `due_at` serves the take of a queue's due reports.

`moltaro_work_schema` holds one row, the version of the schema, which is its primary key. Each
version has a script, its step. The script of version 1 creates the tables of version 1, as 0.1
released it. The script of version 2 brings a schema of version 1 up to version 2: it adds
`moltaro_work_report` and changes the row from 1 to 2. Creating the table takes no lock on
`moltaro_work_item`, because no foreign key points to it.

- **The steps.** `ApplySchemaAsync` applies, in order, every step that the database lacks: both
  where there is no schema, the step of version 2 at version 1, none at version 2. A migration tool
  applies the same scripts, each once and in the order of their versions.
  `GetSchemaScript(version)` of each store returns them. Nothing brings a schema down.
- **Refusals.** A store refuses, in `ApplySchemaAsync` and in `CheckDatabaseAsync`, a database whose
  version is neither its own nor an earlier one. `CheckDatabaseAsync` refuses an earlier one too,
  naming both versions and saying that `ApplySchemaAsync`, or the script of version 2, brings it
  up. A worker on version 1 ends its run.
- **Calls at once** end with one version row, 2, also beside a call of 0.1. The exception is
  MySQL, where a late row 1 of a call of 0.1 may stay beside it until the next `ApplySchemaAsync`.
  The section of each database says how.
- **0.1 beside version 2.** A process of 0.1 refuses version 2 in `ApplySchemaAsync` and
  `CheckDatabaseAsync`, so a worker of 0.1 does not start on it. The exception is MySQL while such
  a late row 1 stays, which lets 0.1 start.
  - One that runs on version 2 goes on claiming and writing items, because version 2 only adds a
    table.
  - But its give-ups write no report: the items it gives up are never reported, and retention
    still deletes them.
  - An enqueue of either version works on a schema of either version.

Rules every provider keeps:

- **Exact comparison.** Queue names, keys and scopes compare exactly, case included: their columns
  use a binary collation. SQL Server's ignores trailing spaces, so a key or a scope may not end with
  one.
- **Times** are stored in UTC to the microsecond, truncated.
- **No foreign key**, because `READPAST` and skip-locked reads still wait on them.
- **Limits that the schema fixes.** These limits change only with the schema's version.
  - A queue name is at most 100 characters, a key and a scope at most 200, as their columns fix.
    The core refuses a longer one.
  - A reason is at most 4000 characters, as SQL Server's `nvarchar(4000)` fixes it, while
    PostgreSQL's and MySQL's `reason` is `text`. So that every provider stores a reason, the
    worker:
    - cuts a longer one, the text of an exception or a handler's own, to that length, never inside
      a surrogate pair;
    - replaces U+0000 and each unpaired surrogate in it with U+FFFD.

## Reading the tables

There is no read API. The tables, their columns and the states above are part of the contract. So
an application reads them with its own SQL, read only: the history of its runs, or its dead items
with their reasons. It writes to them only through the store.

A strict read takes locks:
- On SQL Server a read of these tables at REPEATABLE READ or SERIALIZABLE, in a transaction of the
  application, keeps locks on the rows it read until that transaction ends. Claims, heartbeats,
  deletes, takes of reports and the writes of an item's holder wait for them. A transaction that
  then enqueues may deadlock with one of them. A read at READ COMMITTED keeps none.
- On MySQL a plain read of these tables at SERIALIZABLE takes shared next-key locks on the index
  records it reads, the record after them included. A claim, a fenced write or a delete that moves
  an entry of an index into such a locked gap waits for that transaction. A claim of the queue
  whose entries come just before those that the read locked does so.

The history of a run queue is its rows, for example the latest runs of the queue `imports`:

```sql
SELECT id, state, attempts, enqueued_at, claimed_at, finished_at, reason
FROM moltaro_work_item
WHERE queue = 'imports'
ORDER BY enqueued_at DESC
```

A run's states:
- waiting (1) or held (2) while it is active;
- after success, finished (3), with its attempts, its times and its last reason, for the queue's
  finished retention;
- given up, dead (4), with the reason, for the dead retention. Its `id` is what a requeue takes.

`attempts` counts its claims since it was added or requeued, less those a release or a defer gave
back. `claimed_at` is its last claim and `finished_at` the time it finished or died. A coalescing
or log item is deleted after success, so only its waiting, held and dead rows are there.

The dead items of a queue whose report has not succeeded yet are the live rows of
`moltaro_work_report`, those whose item is dead with the report's fence:

```sql
SELECT item.id, item.finished_at, item.reason, report.due_at
FROM moltaro_work_report AS report
JOIN moltaro_work_item AS item ON item.id = report.item_id
WHERE report.queue = 'imports' AND item.state = 4 AND item.fence = report.fence
ORDER BY report.due_at
```

`due_at` is when a worker may take the report next: the give-up's time until a take, then the end of
that take's lease. A row whose item is not dead with its fence is stale, its item requeued, revived
or deleted, and the next take that reaches it deletes it.

## PostgreSQL

- **Version.** PostgreSQL 15 or later, the oldest release supported on 26 November 2026.
- **Database.** Its encoding is UTF8. `CheckDatabaseAsync` checks it together with the schema
  version.
- **Scripts.**
  [`version-1.sql`](../src/Moltaro.Work.PostgreSql/Schema/version-1.sql) and
  [`version-2.sql`](../src/Moltaro.Work.PostgreSql/Schema/version-2.sql) in
  `src/Moltaro.Work.PostgreSql/Schema`, which `PostgreSqlWorkStore.GetSchemaScript(1)` and `(2)`
  return.
  - `ApplySchemaAsync` applies the steps that the database lacks in one transaction, all or
    nothing. An application with a migration tool of its own applies each once with that tool
    instead.
  - Of two calls at once that find a step missing, the CREATE TABLE of the later one waits for the
    earlier one's transaction and then fails as a duplicate:
    - of a key of the catalog (23505);
    - of the table (42P07);
    - or, where the earlier one committed between the checks of the table's name and of its row
      type's name, of that type (42710).
  - The later call reads the version again and applies the steps still missing. So one that loses
    to a call of 0.1 on an empty database applies step 2.
  - The tables are created in the connection's default schema, the first of its `search_path`,
    where the store looks for them.
- **Isolation.** The store's own transactions run at READ COMMITTED, which it sets on each. The
  caller's transaction of an enqueue may run at any isolation.
- **Rights.** The role of an enqueue needs, besides its rights on the tables, USAGE on the sequence
  of `id` of `moltaro_work_item`, because the enqueue draws the new item's id itself. Without it
  the enqueue fails with `insufficient_privilege` (42501).
- **Errors of an enqueue.** At REPEATABLE READ or SERIALIZABLE, an enqueue that meets a concurrent
  change of its key fails with `serialization_failure` (40001). At any isolation an enqueue may fail
  with `deadlock_detected` (40P01). Both reach the caller as a `PostgresException`, and the
  transaction is then aborted: it takes nothing but a rollback.
- **A fenced write in a deadlock.** A completion, a retry, a give-up and a release wait for a lock
  on their item's row. A transaction may lock that row while one waits: an enqueue of its key in a
  short window of its statement, or a lock taken outside the store. The database may then end the
  write as a deadlock victim (`deadlock_detected`, 40P01). The task reports it, and the item is
  claimed again after its lease.
- **The outcomes of a batch.** One write statement followed by the deadline read.
  - Except for one completion, the outcomes travel as arrays, one element per outcome: of the ids, the fences, the kinds, the
    delays and the reasons. `unnest … WITH ORDINALITY` numbers them.
  - It locks every item of the batch with one `SELECT … ORDER BY item_key, id FOR UPDATE`, whose
    locks follow its sort, the items without a key last. A set `UPDATE` or `DELETE` would lock in
    the order of its join instead. Every item is locked before an update, a report or a scope row
    is written.
  - It deletes or updates the items held with their fences. Then it deletes their scope rows and
    adds the reports of the give-ups in id order. PostgreSQL chooses the order between those two,
    and no other statement of the library inverts it.
  - Each outcome's flag comes from the position that the write returns, never from a read after
    it.
  - A caller's enqueue of the batch's keys out of key order may end it as a deadlock victim
    (`deadlock_detected`, 40P01).
- **The batch enqueue.** One command in the caller's transaction: one statement, or two where a
  request is coalescing.
  - The requests travel as arrays, one element per request: of the queues, the keys, the scopes,
    the payloads and the delays. `unnest … WITH ORDINALITY` numbers them. Arrays keep every
    driver's parameter limit out of reach.
  - The first statement upserts the leads in one `INSERT … ON CONFLICT`, one row per key and one
    per request without a key, as the single enqueue of each shape upserts its row. Its `ORDER BY`
    of the queue and the key under the collation `"C"` inserts the rows, and locks the conflicting
    ones, in key order. The requests without a key come last in their queue.
  - With one row per key, the statement never affects a row twice, which PostgreSQL refuses
    (21000).
  - A dead coalescing item is locked and left to the second statement, which revives it.
  - Its errors are those of an enqueue.
- **A transaction that has ended.** Npgsql keeps the connection of a transaction after its commit
  or its rollback, so the core cannot see that it ended. An enqueue on it is refused by Npgsql,
  whose `InvalidOperationException` reaches the caller through the task, and nothing is written.
- **The handler's transaction.** `BeginTransactionAsync` opens a connection of the store's data
  source and begins at READ COMMITTED.
  - A fenced write in it is bound to it. Npgsql follows the session's transaction status, so it
    refuses the write once the transaction ended, with an `InvalidOperationException`, and sends
    nothing.
  - The store's read of the connection of a disposed transaction throws `ObjectDisposedException`
    by the call.
  - After the handler's own commit, a command of the handler that names no transaction runs in
    autocommit and commits at once.
  - An error of a statement aborts the transaction. So the outcome's write fails after an error that
    the handler swallowed, unless it recovered through a savepoint of its own. EF Core's
    `SaveChanges` does so in a transaction that is already open.
  - An enqueue in the handler's transaction keeps the row of its key's item, or of the item it adds,
    locked until the commit, as an application's enqueue does. A heartbeat skips that item, and a
    fenced write of it in another transaction waits for the commit.
  - The outcome's write may end as a deadlock victim (40P01), as "A fenced write in a deadlock"
    says. In the handler's transaction that is a failure of the attempt, counted and written in a
    transaction of the store's own. A write of the store's own that fails so leaves the item to its
    lease.
  - A transaction left open longer than `idle_in_transaction_session_timeout`, where the server sets
    one, is ended by the server, and the attempt is a failure.

The partial indexes keep only the rows each operation reads, and the collation `"C"` compares
bytes, which in UTF-8 is code point order.

## SQL Server

- **Version.** SQL Server 2019 or later, or Azure SQL Database.
- **Database.** READ_COMMITTED_SNAPSHOT is ON, because without it the reads of the candidates of a
  claim deadlock with claims. `CheckDatabaseAsync` checks it together with the schema version,
  before a worker runs. Claims read with `UPDLOCK, READPAST`, because under that setting a plain
  read does not skip locked rows.
- **Sessions.** Every session that changes the tables, the caller's included, needs the SET options
  of filtered indexes: ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT,
  CONCAT_NULL_YIELDS_NULL and QUOTED_IDENTIFIER ON, and NUMERIC_ROUNDABORT OFF. The defaults of
  Microsoft.Data.SqlClient meet them at a compatibility level of 90 or higher.
- **Scripts.**
  [`version-1.sql`](../src/Moltaro.Work.SqlServer/Schema/version-1.sql) and
  [`version-2.sql`](../src/Moltaro.Work.SqlServer/Schema/version-2.sql) in
  `src/Moltaro.Work.SqlServer/Schema`, which `SqlServerWorkStore.GetSchemaScript(1)` and `(2)`
  return: one batch each, without `GO`.
  - `ApplySchemaAsync` applies the steps that the database lacks in one transaction, all or
    nothing. An application with a migration tool of its own applies each once with that tool
    instead.
  - Of two calls at once that find a step missing, the CREATE TABLE of the later one waits for the
    earlier one's transaction and then fails as an object that exists. The later call reads the
    version again and applies the steps still missing. So one that loses to a call of 0.1 on an
    empty database applies step 2.
  - The script of version 1 sets the SET options itself, because `sqlcmd` leaves QUOTED_IDENTIFIER
    OFF.
  - The tables are created in the connection's default schema, where the store looks for them.
  - Lock escalation is off for the item table, so that a large claim or delete never locks every
    queue.
  - The report table keeps the default. A statement of a take or of a write of outcomes locks at
    most 1,000 reports, at most three locks each. That is below the 5,000 locks of one statement at
    which SQL Server escalates.
- **Isolation.** The store's own transactions run at READ COMMITTED. The caller's transaction of an
  enqueue may run at any isolation.
- **Errors of an enqueue.** At any isolation an enqueue may fail as a deadlock victim (1205), and
  under SNAPSHOT with an update conflict (3960). Both reach the caller as a `SqlException`, and SQL
  Server has then rolled the transaction back. Inside its batch the enqueue handles one error
  itself: the duplicate key that a concurrent insert of its key causes once that insert committed.
  It takes that as an enqueue into that item. Every other error reaches the caller unchanged. An
  error in the loop that finds or adds the item ends the command at once, such as a wait for a lock
  beyond the caller's `LOCK_TIMEOUT` (1222).
- **Concurrent enqueues.** The batch of an enqueue declares a table variable, which SQL Server
  creates in tempdb. So enqueues in many transactions at once wait for each other on the pages of
  tempdb. They write fewer items per second than on PostgreSQL and MySQL, as the figures of
  [`README.md`](../README.md#performance) show. `MEMORY_OPTIMIZED TEMPDB_METADATA = ON` brought no
  clear gain in the measurements. An enqueue without the table variable is planned.
- **The batch enqueue.** One batch of statements in the caller's transaction.
  - The requests travel as one XML parameter, an element per request. Its key, its scope and its
    payload travel as the base64 of their UTF-16, as a reason of the outcomes of a batch does.
  - A first statement records them in a table variable in key order: the order of the unique index
    of the active keys under its binary collation, the requests without a key first in their
    queue.
  - A loop then enqueues each lead in that order, one at a time, as the single enqueue of its shape
    does, its handling of a duplicate key included. One statement would lock in the order of its
    plan, which no `ORDER BY` fixes.
  - Its errors are those of an enqueue. Its table variables are in tempdb, as the single enqueue's
    is.
- **Cancellation.** Microsoft.Data.SqlClient reports the caller's cancellation, not a database
  error:
  - of a command it sent, as a `SqlException` of error number 0 or 3980, with "Operation cancelled
    by user." among its errors;
  - of a command not yet sent, as an `InvalidOperationException`.
- **The outcomes of a batch.** One batch of statements.
  - Except for one completion, the outcomes travel as one XML parameter, an element per outcome. One parameter, because SQL
    Server takes at most 2,100 parameters. XML, because every compatibility level reads it, where
    `OPENJSON` needs level 130 and a table-valued parameter a type in the schema.
  - A reason travels as the base64 of its UTF-16. XML cannot carry every character, such as U+0001
    or U+FFFF, and its parser turns CR LF into LF.
  - A first statement records the outcomes in a table variable in the lock order, each with its
    item's scope and key from its snapshot.
  - A loop then locks the recorded items one at a time, in that order, each as its single write
    locks it: the key's entry in the unique index of the active keys, where the item has a key, and
    then the item's row. Both are locked `WITH (UPDLOCK)`, so that the row is judged by its latest
    committed version. One statement would lock in the order of its plan, which no `ORDER BY`
    fixes.
  - Every item is locked before the deletes and the update of the items, the reports of the
    give-ups and the deletes of the scope rows.
  - Each outcome's flag comes from the position that the batch returns.
  - A caller's enqueue of the batch's keys out of key order may end it as a deadlock victim (1205).
- **The handler's transaction.** `BeginTransactionAsync` opens a connection of the store's own and
  begins at READ COMMITTED.
  - It names READ COMMITTED, because a pooled connection keeps the isolation of its last
    transaction. Under READ_COMMITTED_SNAPSHOT the handler's reads see the latest committed rows
    without waiting for locks.
  - Before it sends a fenced write in a given transaction, the store reads the transaction's
    `Connection`, which SqlClient sets to null once the server reported the transaction's end. When
    it is null, the store gives `ArgumentException` without sending anything, because SqlClient
    would run the command in autocommit. That check also sees a `COMMIT` of the handler followed by
    a `BEGIN TRANSACTION`.
  - The handler's writes after that `BEGIN TRANSACTION` never commit. Their transaction is rolled
    back only when the connection pool hands the connection out again or closes it. Until then
    those writes keep their locks, so an idempotent retry that writes the same rows may wait for
    them up to its attempt timeout.
  - The command of the write starts with `IF @@TRANCOUNT <> 1 THROW 50000, …`, in the same round
    trip. It stops the command before its first statement unless the session is in exactly one
    transaction. So a nested `BEGIN TRANSACTION` of the handler fails the write as a
    `SqlException`, a counted failure of the attempt. After such a nested begin, the worker's
    commit would only lower the count and commit nothing.
  - After the handler's own `COMMIT`, or a caught error that rolls the whole transaction back, its
    later statements run in autocommit and commit at once. Such an error is a deadlock (1205), an
    error that aborts the batch and rolls the transaction back, such as a conversion error, or any
    error under `SET XACT_ABORT ON`.
  - Many errors, such as a constraint violation or a lock timeout, undo only their statement and
    leave the transaction open. So a handler that swallowed one commits the rest of its writes with
    the outcome.
  - An enqueue in the handler's transaction keeps the row of its key's item, or of the item it adds,
    locked until the commit, as an application's enqueue does. A heartbeat skips that item, and a
    fenced write of it in another transaction waits for the commit.
  - The outcome's write may end as a deadlock victim (1205). In the handler's transaction that is a
    failure of the attempt, counted and written in a transaction of the store's own.

The filtered indexes stand for PostgreSQL's partial ones, and the checks are spelled out, because
T-SQL does not compare two conditions.

`datetime2(6)` keeps microseconds, in UTC. The collation `Latin1_General_100_BIN2` compares UTF-16
code units, as `StringComparer.Ordinal` does, so a character outside the Basic Multilingual Plane
sorts before U+E000–U+FFFF.

The primary key of `moltaro_work_scope` ignores a duplicate (`IGNORE_DUP_KEY = ON`), because a
claim that checked for the scope's row first would read its snapshot. Of two claims that race for
one free scope, the second waits for the first one's row. Once that row committed, the second
leaves its item out with a warning instead of failing with a unique violation.

## MySQL

- **Version.** MySQL 8.4 or later, with InnoDB tables and row-based binary logging, because reads
  that skip locked rows are unsafe for statement-based replication. MariaDB is not supported.
- **Sessions.** Two settings of a session:
  - `sql_mode` must not hold `NO_BACKSLASH_ESCAPES`, on the store's connections or on a caller's
    connection that enqueues. With it, a single enqueue or a single write of a reason stores each
    backslash of a text twice. A batch enqueue or the outcomes of a batch store each character that
    their JSON escapes as the escape sequence.
  - The store's own sessions need `sql_safe_updates` off, the server's default. Their operations
    that pass ids through a temporary table, as "Rights" says, empty it first with a `DELETE` that
    names no key, which fails with error 1175 when the setting is on. A caller's connection that
    only enqueues may have it on.
- **Scripts.**
  [`version-1.sql`](../src/Moltaro.Work.MySql/Schema/version-1.sql) and
  [`version-2.sql`](../src/Moltaro.Work.MySql/Schema/version-2.sql) in
  `src/Moltaro.Work.MySql/Schema`, which `MySqlWorkStore.GetSchemaScript(1)` and `(2)` return.
  - `ApplySchemaAsync` applies the steps that the database lacks. An application with a migration
    tool of its own applies each once with that tool instead.
  - MySQL commits every `CREATE TABLE` at once, also inside a transaction. So a script or a call of
    `ApplySchemaAsync` that fails halfway leaves the tables it created behind.
  - Each script creates each table only where it is missing and writes its version last, after its
    last table. So a version proves the tables of its step. The script applied again completes
    what a run that failed halfway left, by `ApplySchemaAsync` where the version is missing or
    earlier or by the migration tool.
  - The version write of version 2 inserts the row 2 where it is missing and deletes the row 1.
  - A run of the script of version 1 that began before another call reached version 2 may insert
    its row 1 after that write. The store reads the highest version, so that row changes nothing
    for it, and the next `ApplySchemaAsync` deletes it.
  - A step 2, of `ApplySchemaAsync` or a run of `version-2.sql`, that stops between its insert and
    its delete leaves the rows 1 and 2 the same way, until the next call of 0.2 or later.
  - Until then a process of 0.1, which reads the row 1, starts on version 2 and claims and writes
    items, because version 2 only adds a table. But the items it gives up are never reported, as
    "0.1 beside version 2" says.
  - The tables are created in the connection's database, its default schema, where the store looks
    for them.
- **Isolation.** The store's own transactions run at READ COMMITTED, which it sets on each. The
  caller's transaction of an enqueue may run at any isolation.
  - MySqlConnector sets the level of each transaction it begins for the session, REPEATABLE READ
    where none is named.
  - So only a statement outside such a transaction, on a pooled connection that the store used,
    runs at READ COMMITTED instead of the server's default. That holds unless the pool resets its
    connections, as `ConnectionReset`, on by default, makes it do.
- **Rights.** The store's own operations pass ids from one statement to the next through a
  temporary table of the session. So the database user needs, besides its rights on the tables, the
  right CREATE TEMPORARY TABLES. Without it they fail with error 1044. A batch enqueue passes its
  requests and their results through such a table on the caller's connection. So the user through
  which an application enqueues a batch needs that right too. A single enqueue does not need it.
- **The claim's now.** Each statement of a command has its own `UTC_TIMESTAMP(6)`.
  - So the claim's lock statement writes its now into each candidate it records in the temporary
    table. The command's last `SELECT` reads that now from there for the next due time and the due
    report.
  - Each item is thus either due at the lock statement's now, and so claimable by it, or counted by
    the last `SELECT`.
  - The command uses no user variable, which MySqlConnector refuses unless the connection string
    sets `AllowUserVariables`.
  - A final UNION arm records the lock statement's time even when it locked nothing.
    The extra row has no flag and counts as no candidate.
- **The active keys.** Two tables stand for the item table's `active_key`. A row of
  `moltaro_work_active_key` exists exactly while an item holds its key, and its primary key on
  `queue` and `item_key` is the one mechanism of one item per key. A row of
  `moltaro_work_key_item`, with the same primary key, names the item that holds the key. The
  script says why each is a table of its own.
- **The enqueue.** An enqueue is one round trip in the caller's transaction.
  - No claim, heartbeat or delete waits for the caller's transaction, nor a fenced write of another
    item.
  - A fenced write of the item that the caller wrote into waits for it, by design. So does a second
    enqueue of its key, which, once that transaction committed, enqueues into the same item.
  - A write of a holder whose lease was reclaimed, of a key that a caller enqueued again, waits for
    that caller's transaction before it is refused.

  Enqueues of other keys wait for it in two cases:
  1. At REPEATABLE READ and SERIALIZABLE, InnoDB may copy the record locks of an enqueue as gap
     locks when a page of the key tables splits. That is an enqueue that meets its key's rows, or
     deleted rows of its key not purged yet. Enqueues of new keys, of any queue, that sort next to
     the locked row then wait for the caller's transaction. Concurrent transactions that each make
     many such enqueues may deadlock (1213), which the caller retries as "Errors" of
     [the provider contract](#the-provider-contract) says.
  2. When two enqueues race for one new key and the first rolls back, the second keeps a gap lock
     until its transaction ends, at READ COMMITTED as at REPEATABLE READ. Enqueues, and requeues,
     of keys that sort into that gap wait for it, the first keys of the next queue among them.

  An enqueue without a key is the insert of the item alone.
- **`LAST_INSERT_ID()`.** An enqueue, single or a batch, leaves the session's `LAST_INSERT_ID()`
  at a value of the store's.
  - So an application that needs the id of its own insert reads it before the enqueue.
  - A failed multi-row insert can change it too, though it inserted nothing. So an application
    reads it right after its own insert succeeded.
  - The enqueue carries the item it meets through it, as ten times its id plus its state. That
    overflows above the id 922,337,203,685,477,580, reached only by an `AUTO_INCREMENT` set that
    high by hand. Every enqueue that meets its key then fails with 1690, while new keys and items
    without a key are still added.
- **The batch enqueue.** One command in the caller's transaction. Its steps:
  1. The requests travel as one JSON parameter, an array per request, which `JSON_TABLE` reads.
     Their texts are escaped as a reason of the outcomes of a batch is.
  2. The command records them in the temporary table `moltaro_work_request` of the caller's
     session. It numbers them in key order: the order of the primary key of
     `moltaro_work_active_key` under its binary collations, the requests without a key first in
     their queue.
  3. Then each request, in that order, takes the statements of a single enqueue, in the same
     command. For a request with a key, they lock its key's row, the row that names its item and
     the item's row, each as a single enqueue locks them, or add a new item and the row that names
     it. For a request without a key, they add its new item.
  4. A last update changes the coalescing items that the leads found, and the one result set comes
     last.

  Inside the command:
  - Every join reads the temporary table first and the other table through its primary key,
    `STRAIGHT_JOIN … FORCE INDEX (PRIMARY)`.
  - Each new item gets its id from an insert of its own. The next statement copies it from
    `LAST_INSERT_ID()` into the temporary table, so no consecutive ids are assumed.
  - At `REPEATABLE READ` the command takes the locks of the single enqueues and no gap lock of its
    own.

  Its size: the command holds seven statements per request, about 1.7 KB of SQL per request,
  1.7 MB for 1,000. The texts of the requests come on top: the names of their queues, their keys,
  scopes and payloads. On the wire a text takes a byte per character of ASCII, except where
  `Utf8JsonWriter` escapes a character and MySqlConnector escapes the escape's backslash again:
  - a backslash takes 4 bytes;
  - a control character up to 7;
  - each of `"`, `&`, `'`, `+`, `<`, `>` and `` ` `` 7;
  - each character outside ASCII 7, or 14 outside the Basic Multilingual Plane.

  A command beyond `max_allowed_packet` fails, as the guide's [checklist](guide.md#mysql) says.

  The temporary table stays in the session until the pool resets the connection, as
  `ConnectionReset`, on by default, makes it do. So the application leaves a table of that name
  alone. Creating it commits nothing.
- **Errors of an enqueue.** At any isolation an enqueue may fail as a deadlock (1213), or after
  waiting out `innodb_lock_wait_timeout` (1205) for a row that another transaction holds. Both
  errors reach the caller as a `MySqlException`.
  - After a deadlock MySQL has rolled the transaction back.
  - After a lock wait timeout it has undone that statement alone, unless
    `innodb_rollback_on_timeout` is on.

  So on MySQL a transaction can still commit after a statement failed. "Errors" of
  [the provider contract](#the-provider-contract) asks the caller to roll back after a failed
  enqueue. A transaction that commits instead may leave an item that no write can end and a second
  active item of its key.
- **Cancellation.** MySqlConnector reports the cancellation of a command it sent as an
  `OperationCanceledException`, but sometimes as a `MySqlException`:
  - of error 1317 (query interrupted);
  - of error 1105 when the cancellation interrupted an update of several tables;
  - of error -1 when the cancellation itself timed out.

  That is the caller's cancellation, not a database error.
- **A claim in a deadlock.** When a claim that inserted the row of a scope rolls back while two
  other claims of the queue wait for that row, InnoDB keeps their locks on it as gap locks. One of
  the two then fails as a deadlock victim (1213), as a `MySqlException`. Its worker reports it
  through `Failed` and claims again after its `FailureDelay`.
- **The outcomes of a batch.** One command.
  - Except for one completion, the outcomes travel as one JSON parameter, an array per outcome, which `JSON_TABLE` reads.
    Every character of a reason outside ASCII is escaped, so a reason of any character comes back
    whole.
  - Each UTF-16 character takes at most 7 bytes in the command: 6 of its escape and 1 of
    MySqlConnector's escape of the backslash. So 1,000 outcomes with reasons of 4,000 characters
    take at most about 28 MB, within the default `max_allowed_packet` of 64 MB. A server set lower
    than a command refuses it, and the items of its batch run again after their leases.
  - The command records the outcomes in the temporary table, each with its item's key and scope
    from a consistent read.
  - Two single-table `UPDATE … ORDER BY` statements then lock the recorded items one at a time, in
    the order of their sort, which such an update follows row by row. Each item is locked through
    the locking read of a subquery, as its single write locks it:
    - first the items with a key, in key order, through the key's row, the row that names the item
      and the item's row;
    - then the items without a key, in id order, through the item's row.
  - A third statement records the mark of each held item, because MySQL assigns the columns of an
    update of several tables in no promised order.
  - The deletes and the update of the items, the reports of the give-ups in id order, and the
    deletes of the key's rows and of the scope rows come after every lock.
  - A caller's enqueue of the batch's keys out of key order may end it as a deadlock (1213).
- **The handler's transaction.** `BeginTransactionAsync` opens a connection of the store's own and
  begins at READ COMMITTED, which MySqlConnector sets for the session.
  - MySqlConnector does not see a transaction end by a statement of the session, by a statement
    that commits implicitly or by a deadlock. It would run a later command in autocommit, where
    each statement of a fenced write commits alone.
  - So a fenced write in a given transaction starts with
    `SAVEPOINT moltaro_work_in_transaction; RELEASE SAVEPOINT moltaro_work_in_transaction;`, two
    statements more in its one command. In autocommit the savepoint ends with its statement, the
    release fails with error 1305, and MySQL stops the command before its first lock.
  - That relies on the session's `autocommit = 1`, MySQL's default, which MySqlConnector does not
    set. On a server that sets `autocommit = 0` globally, a statement after the transaction ended
    begins a new one, and the check passes.
  - After the handler's own `COMMIT`, a deadlock (1213) that it caught or a statement that commits
    implicitly, its later statements run in autocommit and commit at once.
  - The write passes the items it locks through the session's temporary table
    `moltaro_work_step`, as the store's own operations do, here on the handler's connection. So
    the handler leaves a table of that name alone. Creating a temporary table commits nothing.
  - An enqueue in the handler's transaction locks as "The enqueue" says, until the commit. An
    enqueue of a new key that raced another keeps its gap lock until then.
  - A deadlock (1213) rolls the whole transaction back, while a lock wait timeout (1205) undoes its
    statement alone. So a handler that swallowed one commits the rest of its writes with the
    outcome.
  - The outcome's write may end as a deadlock (1213). In the handler's transaction that is a
    failure of the attempt, counted and written in a transaction of the store's own.

MySQL has no partial index. The waiting, held, ended and scoped indexes begin with `queue` and then
`state`, which the partial indexes of the other databases filter on or, for the ended one, have as
their second column as well.
- Without a partial index the ended index holds every row. So it is updated on every change of an
  item's state, the price of a retention that reads a range of its own per state.
- The scoped index, `queue`, `state`, `scope`, `due_at` and `id`, holds every row as well. So every
  enqueue and every change of an item's state updates it, the price of a scoped claim that checks
  with one seek that no earlier due item of an item's scope waits.
- Because the four indexes hold every row, the counts of the waiting and the dead items that
  `GetNextDueAsync` returns read the range of their state in whichever of them the optimizer
  picks. The dead items are counted up to 10,001.

`datetime(6)` keeps microseconds and holds UTC, because it has no time zone.

The collations `ascii_bin` and `utf8mb4_0900_bin` compare bytes and code points. So U+E000–U+FFFF
sort before a character outside the Basic Multilingual Plane, where SQL Server and
`StringComparer.Ordinal` put them after it. `utf8mb4_0900_bin` does not pad.
