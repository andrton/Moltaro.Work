# Epic 1: First release

**Status:** approved by the owner on 27 November 2026, with the contract of Stage 1; Stage 1,
S1 to S4B, done and approved by the owner with its samples on 29 November 2026; the contract
of Stage 2, written with the owner's decisions of that day, reviewed and approved by the
owner on 29 November 2026; S5 to S7 done, which closes Stage 2; the architect's review of Stage 2
done on 30 November 2026, and S7R, its refactoring sprint, done; the contract of Stage 3
written, reviewed and approved by the owner on 30 November 2026; S9, S11 and S12 done, which closes Stage 3; the architect's review of Stage 3 done on 30 November 2026, and S12R, its refactoring sprint, done; the contract of Stage 4 written, reviewed and approved by the owner on 30 November 2026; S14 and S15 done, which closes Stage 4; the architect's review of Stage 4 done on 1 December 2026, and S15R, its refactoring sprint, done; S15A done.

## Standing permission

On 26 November 2026 the owner gave the coordinator, for this epic, the standing permission
that [branches and releases](branches.md#who-does-what), "Who does what", describes: for a
closed sprint with no decision of the owner open, the coordinator pushes its branch, opens
the pull request and squashes it into `main` once every CI job has passed. A decision of
the owner is open, and holds a merge, when the coordinator has stopped and asked for it, or
when an open question names the sprint being merged or an earlier one as its limit; a
change listed under [Changes of the contract](#changes-of-the-contract) holds none, because
the contract is a draft until the release. It never covers a release tag, a force-push,
applying a ruleset or changing a setting of the repository.

## Goal

The library as the [concept](../concept.md) describes it, published on nuget.org as
version 0.1.0: the core `Moltaro.Work`, the providers `Moltaro.Work.PostgreSql`,
`Moltaro.Work.SqlServer` and `Moltaro.Work.MySql`, and `Moltaro.Work.Hosting`.

It is for .NET applications that keep their background work in their own relational
database: a feature declares a queue, enqueues items in the transaction of the write that
creates them, and writes a handler. The library claims, leases, fences, retries, gives up,
deletes and wakes, the same way on all three databases.

## Scope

**Included.** Everything sections 2 to 5 and 9 of the concept describe: the three shapes,
rules 1–12, the provider contract and three providers with their versioned schema scripts,
one conformance suite on the real databases in CI, the pure decision component, the
hosting package, the samples, the metrics, the measurement program, the explanations and
the release.

**Left out**, as concept §7 says: a message broker, an enqueue outside the application's
transaction, exactly-once execution, priorities and ordering across scopes, cron expressions,
workflows, a dashboard, other databases, a non-relational store, an administration API beyond
requeue. Recurring work needs no feature of its own (concept §7). Also left out
because nothing needs them now:
- an integration with a data access layer such as Entity Framework Core;
- a read API for items and runs ([PQ4](#pq4-reading-runs-and-dead-items));
- binding options from `IConfiguration`, health checks, logging inside the core;
- configurable table names: the tables live in the connection's default schema;
- a migration runner: the store applies its schema where it is missing, and an application
  with a migration tool of its own applies the script with that tool (D11).

## The study

The study of 26 November 2026 answered how established work queues claim, lease, fence,
retry, give up, clean up and wake, and what SQL each database needs. Its report is not in
the repository; the briefs state the facts they need. Every source was pinned and its
licence read first, by the [rule on sources](process.md#code-modelled-on-another-project).

| Source | Licence | Tag | Commit | Read |
| --- | --- | --- | --- | --- |
| Oban (Elixir) | Apache-2.0 | v2.24.0 | `a315b6dd777ae0abfbbd5c2b1aed21f799080f57` | Source |
| graphile-worker (Node.js) | MIT | v0.18.0 | `4cda192c5df254392a1dff350e5d73f7d2c18a85` | Source |
| Quartz.NET (ADO.NET job store) | Apache-2.0 | v4.8.1 | `10bf35e7409cab54bdcad05a8cf7732d47e5ab5f` | Source |
| River (Go) | MPL-2.0 | v0.51.2 | `8468ff25e2cc7afd790d7037703ae72d8b2138cb` | Documentation only, until the owner answers [Q1](open-questions.md#q1-may-the-source-of-a-project-under-mpl-20-be-read) |
| Hangfire (.NET) | LGPL-3.0 or commercial | v1.8.25 | `1d4778c23410b365b5f9ce35458202efe0b0f3ea` | Documentation only |

**What the plan takes**, as ideas; no code is adapted from any source, so
`THIRD-PARTY-NOTICES.md` stays as it is:
- from graphile-worker and Oban: the skip-locked claim that stamps the holder and counts
  the attempt in the same statement, with the candidates in a CTE so that the limit holds;
  the attempt counted at claim, so that a lost lease costs an attempt (rule 6);
- from graphile-worker: every comparison on the database's clock, partial indexes over
  waiting items, the upsert on the key for coalescing, and a plain table with row locks
  instead of advisory locks for the scope rule, with at most one item per scope in a batch;
- from River's documentation: a partial unique index for "one active item per key";
- from Quartz.NET: a claim token, where a write that matches no row is refused, not
  retried; READ COMMITTED SNAPSHOT on SQL Server with explicit `UPDLOCK, READPAST`, because
  without it candidate reads deadlock with claims;
- from Oban, retention deleted in batches with a row limit; from Hangfire's documentation,
  a lease that its holder keeps renewing.

**A design of our own**, where no source fits: the fence per claim, and the lease with a
heartbeat and a reclaim inside the claim (S6); coalescing while held (S5); scope without
advisory locks (S11); waking with no idle statement (S7); the enqueue under the caller's
isolation and its errors (S5). [Where the concept is silent](#where-the-concept-is-silent)
and the briefs' acceptance fix what each must keep; the stage's contract decides how.
Polling, leader-elected maintenance, completion by id alone and advisory-lock uniqueness
were rejected.

## Requirements

Levels are those of the [work README](README.md); in this epic **Release** is part of the
acceptance. "Today" is the state on 26 November 2026: no code exists.

| # | Requirement | From | Level | Today | Sprints |
| --- | --- | --- | --- | --- | --- |
| R1 | An item is written through the caller's `DbTransaction` and exists only if it commits; the library opens no transaction around the caller's write | Rule 1, D1, principle 1 | Must | Absent | S1, S5, S9, S14, S15 |
| R2 | After the application committed its transaction, one call sets the signal of every queue it enqueued into; the library never commits or rolls back the application's transaction | Rule 2 | Must | Absent | S1, S4A, S5 |
| R3 | The three shapes, as the concept's table of shapes and W2–W4 say | Concept §3, D2 | Must | Absent | S1, S5, S9 |
| R4 | A claim takes due items in a batch; each claimed item gets a new fence; two holders never hold an item; every holder write presents the fence, and a refused one is reported | Rules 4, 5, 9, D3 | Must | Absent | S6, S9, S14, S15 |
| R5 | A heartbeat keeps a lease; an item whose lease ends without a completion is due again, and that was an attempt | Rule 6 | Must | Absent | S6, S7 |
| R6 | Failure and a requested retry make the item due after a backoff; after the attempt limit it is dead with its reason; an explicit requeue puts it back; all of it lives in the item | Rules 7, 8, D5 | Must | Absent | S9 |
| R7 | In a queue that declares scopes, no item is claimed while another of its scope is held, without advisory locks | Rule 10, D9 | Must | Absent | S11 |
| R8 | Retention per queue, deleted in bounded batches, never an item that is not finished or dead | Rule 11, D6 | Must | Absent | S12 |
| R9 | Due times and lease ends are compared with the database's time, and so is the deadline a worker waits for (W6) | Rule 12, D4 | Must | Absent | S5–S7, S12 |
| R10 | A worker waits for its signal, its earliest due time or its idle bound; no statement while nothing is due | Rule 3, D7, principle 5 | Must | Absent | S7, S12 |
| R11 | Every observable timeout and limit is an option with a default, validated when its queue or worker is created, except a limit that a column of the schema fixes | Principle 10 | Must | Absent | S1 |
| R12 | Distinct results: added or coalesced, a write accepted or refused by the fence, requeued or not; never an invented success | Principle 11 | Must | Absent | S1, S5, S6, S9 |
| R13 | The provider contract, and one provider per database with its best SQL, its versioned schema script, which it applies where it is missing, its minimum version and the isolation it needs | Concept §4, D8, D11 | Must | Absent | S1–S3, S4A, S5–S12, S14, S15 |
| R14 | One conformance suite, written once against the provider contract, run by each provider's test project on its real database in CI, with the concurrency cases of `AGENTS.md` | Concept §4, §9; `AGENTS.md` | Must | Absent | S2, S3, S5–S12, S14, S15 |
| R15 | A pure decision component with deterministic tests; every rule of concept §3 held by a deterministic test as PQ3 decides | D10, principle 8, concept §9 | Must | Absent | S7, S9, S12 |
| R16 | The hosting package: a store and workers in a .NET generic host, connected to a Moltaro.Signals `ISignals`; lanes; graceful stop; log lines | Concept §5, D12 | Must | Absent | S4, S7 |
| R17 | Samples of intended use that run to the end with `dotnet run` | `AGENTS.md` | Must | Absent | S1, S2, S4, later sprints |
| R18 | Metrics per queue through `System.Diagnostics.Metrics`: depth, age of the oldest due item, claims, completions, retries, dead items | Concept §9 | Release | Absent | S12 |
| R19 | The measurement program and the figures of concept §9 per provider | Concept §9, principle 13 | Release | Absent | S16 |
| R20 | The explanations of S16, as Markdown and as HTML | `AGENTS.md`, "Documentation" | Release | Absent | S16 |
| R21 | Five packages, each depending only on what principle 12 allows, published together from a version tag through Trusted Publishing | D13, D15, principle 12 | Release | The workflows exist; no package | S1–S4, S18 |
| R22 | `README.md`, the concept, `docs/storage.md` and the explanations say what exists after every sprint | `AGENTS.md`, "Documentation" | Release | Holds: nothing exists and they say so | Every sprint |

## Acceptance

The epic is done when all of the following hold.

1. Every requirement above is delivered. No entry point throws `NotSupportedException`
   and no test is skipped.
2. The tests pass with the assertions they were committed with, except corrections of a
   wrong test made by the rule of the [development
   process](process.md#a-sprint-on-the-full-track).
3. The public surface is the contract of this plan with the changes listed under
   [Changes of the contract](#changes-of-the-contract), and nothing else.
4. From `src`, `dotnet build`, `dotnet test` and `dotnet format --verify-no-changes` pass on
   the `build` job, with PostgreSQL, SQL Server and MySQL as service containers; the
   `windows` job builds and runs the test projects that need no database. The samples run
   to the end; the code in `README.md` compiles against the contract.
5. The figures of concept §9 are recorded per provider in `README.md`, and each target is
   met or its miss was handled by the rule of the
   [development process](process.md#when-to-stop-and-ask-the-owner).
6. The explanations exist in both forms and agree with each other and with the code.
7. `dotnet pack` from `src` produces exactly the five packages, and S18 is done, so that
   the owner can tag `v0.1.0`.

### Changes of the contract

A sprint that changes the draft contract ([process](process.md#the-plan)) lists the change
here for the owner, with the sprint and the reason.

- **S1, `WorkWorker.Failed`.** Every subscriber is called on its own, also when an earlier
  one threw. The owner decided it on 27 November 2026, so that one failing subscriber does
  not keep the others from the report. What follows for `RunAsync` is in S1's brief, under
  `WorkWorker(...)`. S7 implements it.
- **S2, what the store throws by the call.** `WorkTransaction.EnqueueAsync` no longer catches
  what `IWorkStore.EnqueueAsync` throws by the call: only an enqueue whose task faulted or was
  cancelled closes the transaction, as S1's brief says. The provider's `ArgumentException` for a
  connection of another database, which `EnqueueAsync` now documents, leaves the transaction
  open, as the core's own argument errors do, because a refusal by the call wrote nothing. From
  the architect's review after S1, joined to S2 by the planner. S2 makes it.
- **S3, a primary key on the version table.** `moltaro_work_schema` gets the primary key
  `moltaro_work_schema_pk (version)` in all three scripts of version 1. Without it, MySQL with
  `sql_require_primary_key` refuses the script, MySQL's Group Replication refuses every write
  to the table, and PostgreSQL's logical replication refuses to change the version row.
  From the review of S3, decided by the coordinator while the schema is a draft. S3 makes it.
- **S4, the clock of `WorkClient`.** `WorkClient(IWorkStore store, ISignals signals,
  TimeProvider? timeProvider = null)`, where `null` means `TimeProvider.System`, gives its
  workers their clock, and `WorkWorkerOptions.TimeProvider` is removed. The owner decided
  it on 27 November 2026 (Q6), so that the clock W6 ties to the `ISignals` is given once,
  next to it, and two workers of one client cannot differ. `AddWork` passes `null`, the
  clock that `Moltaro.Signals.Hosting` 0.1.0 also gives its `ISignals` by default; the
  owner chose it on the same day over the container's `TimeProvider`, which that package
  does not read. S4 makes it.
- **S4A, `WorkTransaction.WakeAsync` replaces `CommitAsync`.** The application commits its
  own `DbTransaction`, or rolls it back, and after a commit calls `WakeAsync`, which sets the
  signal of every queue a successful enqueue of the transaction reached. The owner decided
  it on 28 November 2026, reading samples 01 and 02: the application's transaction is the
  application's from its begin to its commit or rollback, and a library that commits it is
  wrong in principle. ADO.NET reports no commit, so the wake is a call of its own; an
  integration of a data access layer may make it later. S4A makes it; S5 implements
  `WakeAsync`.
- **S4A, `IWorkStore.ApplySchemaAsync`.** The store applies its own schema where it is
  missing, changes nothing where its version is in place and refuses another version;
  `SchemaScript` and `SchemaVersion` stay for an application with a migration tool of its
  own. The owner decided it on 28 November 2026, reading sample 02, so that an application
  needs no code of its own to create the tables. S4A makes it; S5, S14 and S15 implement it.
- **S4B, `WorkWorker.AttemptEnded`.** Raised once for every attempt whose outcome the worker
  wrote, or whose write the fence refused, after that write, with `WorkAttemptEndedEventArgs`
  and `WorkAttemptOutcomeEnum`; its subscribers follow the rules of `Failed`. The owner
  accepted it on 29 November 2026, with the API review: an application saw how an attempt
  ended only by reading the table. S4B makes it; S7 raises it.
- **S4B, `WorkHandlerResult`.** `IWorkHandler.HandleAsync` returns `Completed`,
  `Retry(reason)` or `GiveUp(reason)`, whose `Kind` is `WorkHandlerResultEnum`, which gains
  `GiveUp`. The owner accepted it on 29 November 2026: a handler could neither give up an
  item that cannot succeed nor say why it asked for a retry. S4B makes it; S7 and S9
  implement it.
- **S4B, `WorkWorkerOptions.AttemptTimeout`.** One hour by default: at the timeout the
  handler's token is cancelled and the attempt's lease is renewed no more; the handler's result
  then counts as usual, and a failure after the timeout is recorded as the timeout. The owner
  accepted it on 29 November 2026: a handler that hung kept its item through its heartbeats for
  ever. S4B makes it; S7 implements the cancellation and the end of the renewals, and S9 the
  record of a failure as the timeout.
- **S4B, a log or run item requires a payload.** `WorkTransaction.EnqueueAsync` refuses a
  `null` payload for a log or run queue; `""` is an item without data. The owner accepted it
  on 29 November 2026: a payload forgotten at the call is refused there, and
  `WorkItem.Payload` is `null` only for a coalescing item. S4B makes the check; S9 stores it.
- **S4B, `delay` replaces `dueAt`.** `WorkTransaction.EnqueueAsync` and
  `IWorkStore.EnqueueAsync` take a `TimeSpan?` counted from the database's now, zero to
  3650 days. The owner accepted it on 29 November 2026: an instant of the application's clock
  compared two clocks, which rule 12 forbids everywhere else. S4B makes the check; S5
  implements it.
- **S4B, `Join` remembers its connection.** `WorkClient.Join` refuses a transaction without a
  connection, and an enqueue is refused once the transaction's connection is another object.
  The owner accepted it on 29 November 2026: a `WorkTransaction` used after its transaction
  ended went unnoticed when Npgsql recycled the transaction object for another connection.
  S4B makes it; S5 holds it on Npgsql.
- **S4B, `WorkEnqueueStatusEnum.KeyActive`.** A log or run enqueue whose key an active item
  has reports `KeyActive`; `Coalesced` is for coalescing alone, and "idempotent" no longer
  describes such a key. The owner accepted it on 29 November 2026: such an enqueue drops its
  payload, which `Coalesced` hid, and the key keeps a second item out only while the first is
  active. S4B makes it; S9 implements it.
- **S4B, `FinishedRetention` and `DeadRetention`.** `Retention` of `WorkQueueOptions` and
  `WorkQueue` becomes `FinishedRetention`, 7 days by default, and `DeadRetention`, 30 days,
  is new; the retention index of the three version-1 scripts becomes `(queue, state,
  finished_at)`. The owner accepted it on 29 November 2026: a dead item waits for a fix and a
  requeue, which can take longer than a run's history is worth keeping. S4B makes it; S12
  implements it.
- **S4B, the log lines of `AddWorkWorker`.** Warning for an attempt that failed and whose item
  is retried: the handler threw, returned no result, or ran longer than its attempt timeout;
  Error for a dead item; Warning for a write the fence refused; Error for `Failed`. Completed,
  released and plain retried attempts write nothing. The owner accepted it on 29 November 2026:
  a dead item and a lost lease left no line in the log. S4B makes it; S7 and S9 implement it.
- **S6, `ClaimAsync` reports whether more is claimable.** `IWorkStore.ClaimAsync` returns
  `WorkClaimResult(IReadOnlyList<WorkClaim> Claims, bool MoreClaimable)` instead of the list
  alone. The owner decided it on 29 November 2026 (Q3): a worker whose claim filled its free
  lanes hands the signal on only when more is claimable, so that one lane, the default, does
  not cost a claim and a look for nothing with every item. S6 makes it.
- **S6, `HeartbeatAsync` reports what it renewed.** It returns `WorkHeartbeatResult(Renewed,
  Refused)`, lists of the objects of `claims`; a claim in neither has a row that another
  transaction locks, which may count neither as renewed nor as refused (the coordinator, after
  review round 1, 29 November 2026). S6 makes it.
- **S7, waiting, handing on and a failed wait.** The remarks of `RunAsync` on waiting and on
  handing on take the words of W7 and W16. After a failed wait for the signal, the worker
  raises neither event during its stop, and `RunAsync` ends with the wait's exception alone:
  the planner's answer to Q5. S7 makes both.
- **S9, the lease's token.** A token source on the worker's clock cancels the handler's token
  at the lease's end, as for the timeout (question A of the architect's review of Stage 2). The
  sentences of `IWorkHandler.HandleAsync` and `RunAsync` on it become: "The token is cancelled
  at the lease's end by the worker's clock, as a system timer fires: up to one tick of it early,
  or a few milliseconds late, when another worker may already hold the item. The fence, not the
  token, decides who may write: it refuses this holder's write once another claim took the
  item." S9 makes it.
- **S9, a give-up before the handler.** A claim beyond the attempt limit gives its item up
  without the handler: `WorkAttemptEndedEventArgs.Exception` is `null` then, and the summary of
  `WorkAttemptOutcomeEnum.Dead` and `RunAsync` name the case. The planner. S9 makes it.
- **S11, the next claimable time of a scoped queue.** `WorkNextDue.UntilClaimable` leaves out a
  waiting item whose scope is held. The owner decided it on 29 November 2026 (Q2), so that a
  due item behind a held scope does not hide the later due times of the other scopes. S11
  makes it.
- **S11, `RunAsync` on scopes.** Its remarks say that a worker hands on once at its stop when a
  completion, a retry or a give-up of its own ended an attempt since its last claim (W16);
  that a due item a transaction locks holds back the other items of its scope until that
  transaction ends; and that a due time learned before another item of its scope was claimed costs
  a claim and a look, or a hand-on. The coordinator decided them after review round 1 of S11, from
  the breaker's findings F2 and F3 and the reviewer's P3-1. S11 makes them.
- **S12, `WorkMetrics`.** A public static class with `MeterName`, `"Moltaro.Work"`, whose
  remarks name the seven instruments of S12's brief; the plan fixed their names. S12 makes it.
- **S12, `WorkNextDue.Depth` and `OldestDueAge`.** The look also returns the number of the
  queue's waiting items and the age of its oldest due one, for the gauges: no statement more,
  but every look counts the waiting index, and S12 reports that time over 100 000 waiting
  items. A change of the provider contract, left to the owner with this stage. S12 makes it.
- **S12, a look at a backlog.** `RunAsync`'s remarks gain W16's sentence of Q10: "A claim that
  fills its free lanes is followed by a look once the last look is an idle bound old, so that a
  worker whose claims keep finding more still deletes expired items and reports its gauges." S12
  makes it.
- **S12, the timing of deletes.** `RunAsync`'s remarks and `docs/storage.md` say that a worker
  deletes at an item's expiry, or at most an idle bound later after a delete that took fewer than
  its batch, as W7 now says. The coordinator decided it on 30 November 2026, after review round 1
  of S12: under W7's former rule every look after a delete that took nothing, behind a lock, armed
  the reached expiry again and cost an empty delete and a look, and every expiry of a single run
  woke every worker of the queue to deletes that took nothing. S12 makes it.
- **S12R, what `RunAsync`'s remarks state.** They state the worker's guarantees only; what a case
  costs in statements or in time moves to `docs/storage.md`, "What waiting costs", which the
  contract of Stage 4 wrote. The owner decided it on 30 November 2026 (Q11): a simplification of the
  loop must not become a change of the contract. S12R makes it in code, as its entry 6.
- **Stage 4, one command per operation.** `docs/storage.md`, "The provider contract", gains the rule
  "Statements": every operation in a transaction of the store's own, `ApplySchemaAsync` and
  `CheckDatabaseAsync` aside, sends one command or one batch. The planner's answer to question B of
  the architect's review of Stage 3, 30 November 2026: the worker's cases count statements exactly,
  and statements per item (concept §9) compare across providers only so. PostgreSQL keeps it; S14
  and S15 keep it.
- **S14, the scope's primary key ignores a duplicate.** SQL Server's version-1 script declares
  `CONSTRAINT moltaro_work_scope_pk PRIMARY KEY CLUSTERED (queue, scope) WITH (IGNORE_DUP_KEY = ON)`,
  so that of two claims that race for one free scope the second waits and leaves its item out, as
  on PostgreSQL, instead of failing with a unique violation (S14's brief). The planner, with the
  contract of Stage 4, while schema 1 is a draft. S14 makes it.
- **S15, a temporary table, a deadlock of claims and the cancellation.** `MySqlWorkStore` and
  `docs/storage.md` say that the store's user needs the right CREATE TEMPORARY TABLES, that a claim
  may fail as a deadlock victim (1213) in the one case S15's brief names, which W12 covers, and the
  sentence of Q4 that `SqlServerWorkStore` has, because MySqlConnector reports a command cancelled
  through its token now and then as its own error. The planner, with the contract of Stage 4. S15
  makes it. By the coordinator's decisions of 1 December 2026, after S15's verification and review,
  the MySQL section of `docs/storage.md` also says how an enqueue locks the rows of its key, the two
  residues of its locks, and which statements MySqlConnector leaves at READ COMMITTED. The owner
  approved the two residues, the misuse of a commit after a failed enqueue and the limit of the
  enqueue's ids as stated limitations on 1 December 2026.
- **S15, MySQL's active keys in tables of their own.** MySQL's version-1 script has no `active_key`
  and no unique index on it, but two tables, `moltaro_work_active_key (queue, item_key)` and
  `moltaro_work_key_item (queue, item_key, item_id)`, each with its primary key on `queue` and
  `item_key`: a row of the first exists while an item holds its key, a row of the second names that
  item. InnoDB checks a unique secondary index for a duplicate under next-key locks, which lock the
  entry after the key as well, so an enqueue that met an unpurged entry of its key kept a delete, a
  fenced write and an enqueue of a neighbouring key or queue waiting until the caller's transaction
  ended; a primary key is checked under a lock of the key's own record. The row that names the item
  is a table of its own, inserted after the item, because an update of a row that the caller
  inserted makes its lock explicit, and at REPEATABLE READ InnoDB copies an explicit lock as a gap
  lock when a page splits. The coordinator's decisions of 1 December 2026, after S15's review: a
  change of the schema before the first release, made and listed under "When to stop and ask the
  owner" of the development process. S15 makes it.
- **S15, a heartbeat of no claims.** `IWorkStore.HeartbeatAsync` of no claims returns two empty
  lists at once and sends no statement, cancelled if the token already is; a shared case states it.
  S15's breaker found MySQL's store failing with 1064, and SQL Server's fails with a syntax error.
  The coordinator's decision of 1 December 2026. S15 makes it, in every store.
- **S14, what an application's read of the tables costs on SQL Server.** `docs/storage.md`,
  "Reading the tables", says that on SQL Server a read of the tables at REPEATABLE READ or
  SERIALIZABLE, in a transaction of the application, keeps locks that claims, heartbeats, deletes
  and the writes of an item's holder wait for until that transaction ends, which `READPAST` does not
  skip, and SERIALIZABLE's range locks cannot be skipped at all. It describes, and requires nothing:
  the library works in the isolation of the transaction that calls it and runs its own at READ
  COMMITTED. The breaker of S14 found it; the owner approved it with S14 on 1 December 2026 and its
  wording as a description, not a requirement, on the same day.
- **S15A, two waits of MySQL's store, stated.** The MySQL section of `docs/storage.md` says that a
  write of a holder whose lease was reclaimed, of a key that a caller enqueued again, waits for that
  caller's transaction before it is refused, and that the gap kept by the second of two enqueues
  that raced for a new key, once the first rolled back, holds back requeues of keys in that gap as
  well as enqueues. Both waits predate S15A and cost no guarantee; S15A's review and breaker found
  them. The owner approved both sentences on 4 December 2026.
- **S15A, MySQL's schema script applied as it is.** MySQL's version-1 script creates each table with
  `CREATE TABLE IF NOT EXISTS` and writes its version row last, after the last table, so that the row proves the tables
  exist and the script, applied again after a run that failed halfway, completes them; `MySqlWorkStore.ApplySchemaAsync` runs it as it
  is, and its parser of the script goes. The schema and its version do not change. The owner decided it on 1 December
  2026, after the architect's review of Stage 4 found that the parser, about 60 lines, cuts at every `;`, so that a later
  version with a `;` in a comment or a literal would break it. S15A makes it.
- **S15A, the errors of an enqueue.** The remarks of `IWorkStore.EnqueueAsync` and `WorkTransaction.EnqueueAsync`, W10
  and "Errors" of `docs/storage.md` say in the same words: "A database error that ends the enqueue reaches the caller through the task, as the driver's
  `DbException`, and the transaction is as its database leaves it: rolled back, aborted, or with that statement alone
  undone. The provider retries neither that statement nor the transaction. Inside its statement it may handle one error
  itself: the duplicate key that a concurrent enqueue of the same key causes once that enqueue committed, which it takes
  as an enqueue into that item. Each provider documents which errors its enqueue can raise at which isolation." They
  said that a provider neither catches nor retries a database error, which SQL Server's batch, approved with S14, does
  not keep: it takes the duplicate key (2601) of a concurrent enqueue of its key that committed as an enqueue into that
  item. The owner decided it on 1 December 2026, after the architect's review of Stage 4. S15A makes it.
- **S15A, at most 1,000 claims.** The `count` of `IWorkStore.ClaimAsync` is at most 1,000, and so is the number of the
  `claims` of `HeartbeatAsync`: the most lanes of a worker (`WorkWorkerOptions.Lanes`), which the core keeps already.
  Their parameters and the provider contract of `docs/storage.md` say so. SQL Server's heartbeat relies on it: one
  `VALUES` takes at most 1,000 rows, and its batch then sends 2,002 of SQL Server's 2,100 parameters. The owner decided
  it on 1 December 2026, after the architect's review of Stage 4. S15A makes it.
- **S16A, the index of scoped queues.** The three version-1 scripts gain the index `moltaro_work_item_scoped`: on
  PostgreSQL on `(queue, scope, due_at, id)` where `state < 2 AND scope IS NOT NULL`, on SQL Server on the same columns
  where `state = 1 AND scope IS NOT NULL`, on MySQL on `(queue, state, scope, due_at, id)`, which holds every row there.
  PostgreSQL's predicate is the coordinator's decision of 5 December 2026, after review round 1, as S16A's brief says. It serves one operation, the scoped claim's check that no
  earlier due item of an item's scope waits, so that the scoped claim and the next claimable time walk the waiting items
  in due order instead of reading every due item of the queue. Each script's comment and `docs/storage.md` say so. The
  owner's rule of 1 December 2026 adds it on every provider, because one scoped claim of 20 took more than 100 ms on each
  in the coordinator's run of S16. Version 1 is changed in place while the schema is a draft; a database created from
  version 1 before S16A lacks the index, and its claims stay correct and can be slow. S16A makes it.

## Open questions

Each question changes a guarantee, a decision or a rule, so it is the owner's. The contract
of Stage 1 is written with the recommended answer; another answer changes the brief named.

**Answered.** The owner took every recommended answer on 27 November 2026, by merging this
plan: PQ1 (a), PQ2 (a), PQ3 (a) with the wording it gives, PQ4 (a), PQ5 (a) with the
acceptance of the SQL Server licence, PQ6 (a), PQ7 (b) and PQ8 (b).

### PQ1. What an enqueue does to a dead coalescing item

The concept says what an enqueue does to a coalescing item that waits or runs, not to one
that is dead. One row per key holds in every state
([S2](#s2--the-postgresql-provider-contract-and-schema)).
- **(a) It revives the item:** the item becomes waiting with the due time of the enqueue
  and its attempts counted from zero; its last reason stays until the next failure. An
  enqueue while the item is held and ends dead does the same when it gives up.
- **(b) It leaves the item dead:** the enqueue writes nothing and reports a status of its
  own, `Dead`; only a requeue, or retention, ends the dead item.

**Recommended: (a).** A coalescing item says "this object needs attention" and its handler
reads the current state, so after a fix of the data or the code the next write processes
the object again; a poison key costs at most the attempt limit per write. Under (b) every
later write waits for a requeue. Briefs: S1, S2, S5, S9.

### PQ2. Whether a log item can be kept after success

The concept's table says a log item is "deleted, or kept for its retention" after success,
and a run is "kept with its outcome for its retention". A log item that is kept behaves as
a run: kept with its state, attempts and times.
- **(a) No option:** log items are deleted after success; an application that wants the
  history declares a run queue. The concept's cell becomes "Deleted".
- **(b) An option `WorkQueueOptions.KeepFinished`,** valid for a log queue only.

**Recommended: (a)**: one shape for one need, and no option whose meaning depends on the
shape. Briefs: S1, S9; with (b), `KeepFinished` joins S1's contract.

### PQ3. Where each rule of section 3 is tested

Concept §9 and `AGENTS.md` say that every rule of §3 has a deterministic test of the pure
component. Principle 8 names "what may be claimed" among its decisions, while principle 9
and rule 12 put every comparison of due times and lease ends into SQL with the database's
clock.
- **(a)** The decision component holds what the worker decides in .NET: run or give up after
  a claim, complete, retry with which delay or give up after a handler, how long to wait,
  when a lease counts as lost. A rule decided by SQL on the database's clock — claimability,
  lease ends, fences, scopes, expiry, the shapes' upserts — is held by a deterministic case
  of the conformance suite, which moves the database's clock for its queue instead of
  waiting ([S2](#s2--the-postgresql-provider-contract-and-schema)). Rule 12 itself is held
  by the review of the SQL, because the tests and the database share one clock. The plan
  maps each rule to its tests ([Rules and their tests](#rules-and-their-tests)).
- **(b)** The decision component also states every SQL predicate as a pure function, and
  the conformance suite checks each provider against it.

**Recommended: (a)**: under (b) every predicate exists twice, once in C# that production
never calls. The sentence of §9 and of `AGENTS.md` would read "a deterministic test, of the
pure component where .NET decides and of the conformance suite where SQL decides, and rule
12 by the review of the SQL"; S1 makes the edit as the owner words it.

### PQ4. Reading runs and dead items

A run is kept "so that an application can show its history"; a dead item is requeued by
its id. The concept names no read operation among the provider's operations (§4).
- **(a)** No read API in 0.1.0. The tables, columns and states are part of the contract in
  `docs/storage.md`, and an application reads them with its own SQL, read only.
- **(b)** A read API, for example `WorkClient.GetItemAsync(queue, id)`, as a new provider
  operation.

**Recommended: (a)**, as concept §7 leaves "an administration API for dead items beyond
requeue" for later. Briefs: S2, S3, S9.

### PQ5. The connection strings of the CI service containers

`AGENTS.md` says no connection string goes into Git. The `build` job of CI and the job of
Publish, which runs the same tests before it packs, need connection strings to their
PostgreSQL, SQL Server and MySQL service containers, whose passwords exist only inside the
job.
- **(a)** The owner approves exception X1: `ci.yml` and `publish.yml` name the connection
  strings of their own service containers, with throwaway passwords, and nothing else in
  the repository does.
- **(b)** The passwords are repository secrets, which D15 avoids for publishing.

**Recommended: (a)**; a secret would protect nothing. The SQL Server image runs only with
`ACCEPT_EULA=Y`, which accepts Microsoft's licence: the owner accepts it with this answer.
S2 records X1 in [exceptions to the rules](exceptions.md), in force from S2.

### PQ6. Where the conformance suite lives

`AGENTS.md` puts code that several test projects share into `Moltaro.Work.TestSupport`,
which "contains no tests", and says the conformance suite is "shared by the provider test
projects".
- **(a)** The suite is a set of abstract test classes in `Moltaro.Work.TestSupport`, folder
  `Conformance`. TestSupport is no test project and runs nothing; the suite runs only in
  the classes each provider's test project derives from it.
- **(b)** A project `Moltaro.Work.Conformance` of its own, not listed in "Layout".

**Recommended: (a)**: no new project, and the rule's purpose — nothing runs in TestSupport —
holds. Briefs: S1, which edits that sentence of `AGENTS.md` as the owner words it; S2.

### PQ7. What a stop does to the attempt that runs

Concept §5 says claimed items are "completed or released when the host stops"; rule 6
counts a lost lease as an attempt, and the attempt is counted at claim.
- **(a)** A release counts the attempt, as a lost lease does: at the attempt limit the item
  is given up, so an item that never failed can die of deploys.
- **(b)** A release gives the attempt back: the item is waiting at once with the attempts it
  had before the claim, through a fenced `IWorkStore.ReleaseAsync`.

**Recommended: (b)**: the worker knows that the stop, not the item, ended the attempt, and
"released" says no more. A handler that hangs gains nothing from (b): its heartbeats keep it
held either way. Briefs: S1 (`ReleaseAsync`), S9.

### PQ8. An enqueue while a coalescing item waits out its backoff

The table of shapes moves the due time of a waiting item to the earlier of the two; rule 7
makes a failed item due "after a backoff". They disagree for an item that waits for a retry.
- **(a)** The table wins: every enqueue can end a backoff, so during an outage a hot key uses
  up its attempts in seconds.
- **(b)** Rule 7 wins: an enqueue moves the due time only of an item waiting with attempts
  at zero; one that waits for a retry keeps its due time, and the enqueue reports
  `Coalesced`.

**Recommended: (b)**: the backoff protects what fails, and nothing is lost, because the
retry reads the current state. Briefs: S1, S2 (`docs/storage.md`), S5, S6.

## Where the concept is silent

What follows from a rule that already stands, decided by the planner and reported to the
owner with this plan. Briefs point to these entries; the contract of Stage 1 carries them.

- **W1. Identity.** An item is identified by a `long` that the database assigns. A claim is
  named by the item's id and its fence: the fence grows with every claim and is never
  reset, so the pair never repeats.
- **W2. Keys of logs and runs.** A key of a log or run item is unique among the queue's
  active items, those waiting or held: the run row of the concept's table, applied to logs,
  whose idempotent enqueue the concept names without another rule. An enqueue whose key an
  active item has writes nothing and reports `Coalesced` with that item's id. Since S4B it
  reports `KeyActive`, and the key is no longer called idempotent.
- **W3. Coalescing.** One row per key in every state. An enqueue while the item waits sets
  its due time to the earlier of the two, as the concept says, unless it waits for a retry
  (PQ8). An enqueue while it is held sets a mark "run again" with the earliest due time any
  such enqueue asked for. The mark is applied when the attempt ends: a completion makes the
  item waiting again at that time, with attempts counted from zero; giving up does as PQ1
  says; a retry keeps the mark. The scope of a coalescing item is the one of the enqueue
  that added it; a later enqueue does not change it.
- **W4. Payload.** A `string` that the application serializes, usually JSON, stored as text
  in every provider, so that a history can be read in SQL. A coalescing item has none. A
  payload may not contain U+0000, which PostgreSQL cannot store, nor an unpaired surrogate,
  which UTF-8 cannot, so that every provider accepts the same payloads.
- **W5. Due time.** An enqueue may name a `DateTimeOffset` as its due time, compared with
  the database's clock. `null`, or an instant already passed by that clock, means at once.
  Times are stored in UTC to the microsecond, truncated. Since S4B an enqueue names a delay
  from the database's now instead.
- **W6. The deadline of a wait.** The provider returns durations computed in SQL: from the
  database's now to the next claimable time and to the next expiry. The worker adds the
  shorter one, bounded by its idle bound, to the now of its client's `TimeProvider`, and
  passes that instant as the `until` of `ISignalSubscription.WaitAsync`. A duration
  compares no two clocks, so rule 12 holds; the error is the drift of one clock during one
  wait. The client's `TimeProvider` is therefore the one of its `ISignals`:
  `TimeProvider.System` for both in production, the same fake in tests.
- **W7. Lease ends are not wake-ups.** A worker does not wait for lease ends, which
  heartbeats keep moving, so that no member wakes for nothing. An item whose holder died is
  claimed again by the next claim of any worker after its lease ended, at the latest at an
  idle bound, as rule 3 bounds a lost signal. `UntilClaimable` is zero once a lease has ended
  and is never a future lease end; it leaves out a waiting item whose scope is held, which
  the end of that hold makes claimable (W16). A claim that takes nothing is followed by a
  look. When that claim came at once after a look that returned zero and the new look returns
  zero again, the item is locked by a transaction whose end wakes a worker — a commit and its
  `WakeAsync`, or another worker's write (W16) — so the worker waits for the signal or the
  idle bound, not for that time, and the idle bound covers a rollback. The planner, 30 November
  2026. The owner's answer to Q2 of 29 November 2026 added the held scope and the look after a
  claim that took nothing; the second look after a zero one is the coordinator's, which the owner
  approved with the contract of Stage 2 on 29 November 2026. After a delete that took fewer than
  its batch, none included, the worker deletes again no sooner than an idle bound after the look that followed it, with or without a
  free lane: the expired rows left expire one at a time, or are locked, by a requeue or a reviving
  enqueue, whose end wakes a worker, or by another worker's delete, which deletes them or, failing,
  tries again itself. Retention is a lower bound, so a delete up to an idle bound later costs no
  guarantee. A full batch is followed by the next at its look's expiry, so a backlog drains batch
  after batch. A locked expired row costs one delete and one look per idle bound, and a later
  expiry of another item waits until then. The coordinator's decision of 30 November 2026, after
  review round 1 of S12, in place of the planner's rule of that day that a reached expiry counts as
  none at the look after a delete that took nothing: each look after it armed the expiry again.
- **W8. Requeue.** A requeue makes a dead item waiting at once, with attempts counted from
  zero; its last reason stays until the next failure. It runs on the store's own connection
  in a transaction of its own, then sets the queue's signal. It is refused with a status of
  its own when the item is not dead, and, for a log or run item with a key, when another
  active item has that key, also one enqueued at the same moment: never as the database's
  unique violation.
- **W9. Stop.** When the worker stops, it cancels the token of every running handler and
  waits for it. An attempt that ends after the stop began, with anything but `Completed`,
  is released as PQ7 says, so a failure during a stop keeps neither its reason nor its
  backoff. After the stop each outcome is written once; a write that fails
  leaves its item to its lease (rule 6).
- **W10. Errors of an enqueue.** The upsert runs in the caller's transaction at the caller's
  isolation. A database error that ends the enqueue reaches the caller through the task, as
  the driver's `DbException`, and the transaction is as its database leaves it: rolled back,
  aborted, or with that statement alone undone. The provider retries neither that statement
  nor the transaction. Inside its statement it may handle one error itself: the duplicate key
  that a concurrent enqueue of the same key causes once that enqueue committed, which it takes
  as an enqueue into that item. Each provider documents which errors its enqueue can raise at
  which isolation. The caller rolls back and retries its transaction, as for any write. The
  owner's decision of 1 December 2026, after the architect's review of Stage 4, in place of
  the sentence that a provider neither catches nor retries a database error there.
- **W11. Signals.** A worker of queue `q` is a member of group `moltaro.work` on the key
  `moltaro.work.q`, and `WakeAsync` after a commit sets that key. A queue name has no `.`,
  so a set never reaches another queue's key as an ancestor.
- **W12. Failures of the worker itself.** A statement of the worker that fails — the
  database is unreachable, say — is reported through `WorkWorker.Failed`, and the worker
  tries again after `WorkWorkerOptions.FailureDelay`; it never stops on a database error.
- **W13. Handler outcomes.** A handler returns `Completed` or `Retry`; an exception is a
  failure. The reason kept with a failed attempt is the exception's `ToString()`, with U+0000
  and each unpaired surrogate replaced by U+FFFD, cut to at most 4000 characters and never
  inside a surrogate pair; for `Retry` it is a fixed sentence.
  Since S4B a handler returns a `WorkHandlerResult`: a retry may carry its reason, and
  `GiveUp` makes the item dead at once with its reason.
- **W14. Batch size.** A claim asks for as many items as the worker has free lanes, so the
  batch size is `WorkWorkerOptions.Lanes` and needs no option of its own.
- **W15. Exact keys.** Queue names, keys and scopes compare exactly, case included, in every
  provider: their columns use a binary collation. A key or scope may not end with a space,
  because SQL Server ignores trailing spaces when it compares.
- **W16. Handing on.** A set wakes one member of a group (W11), so a worker that knows of
  claimable work it does not take sets the queue's key itself: after a claim that filled its
  free lanes and reported more claimable work, when a due time it knows is reached while no
  lane is free, once for that time, after it released an item at its stop, and once at its stop
  when a completion, a retry or a give-up of its own ended an attempt since its last claim,
  because a stopping worker claims nothing (the coordinator, after review rounds 1 and 2 of S11).
  After any other write of its own that ends an attempt, it takes what that write made claimable on
  the lane the write freed: it claims again when its last claim reported more, and otherwise
  looks, which finds an item that the write made waiting at once — a completion that applies
  a mark, the end of a hold in a scoped queue. After a retry, its next deadline is at most
  the retry's delay. While no lane is free it does not wait for its signal, which a set then
  hands to another member or leaves pending for its next wait. A worker woken for nothing
  costs a claim and a look. The owner's answer to Q3 of 29 November 2026 made the claim
  report whether more is claimable. A claim that fills its free lanes is followed by a look
  once the last look is an idle bound old, so that a worker whose claims keep finding more still
  deletes expired items and reports its gauges: the planner's answer to Q10.

### Rules and their tests

How each rule of concept §3 is held, by PQ3 (a). "Policy" is the decision component,
tested in `Moltaro.Work.Tests`; "conformance" is the suite on each real database.

| Rule | Held by | Sprint |
| --- | --- | --- |
| 1. Enqueue is transactional | Conformance: after a rolled-back enqueue the same key is added again (`Added`), after a committed one it coalesces (`Coalesced`); claims: a committed item is claimable | S5, S6 |
| 2. New work wakes a worker | Conformance, worker: a commit and its `WakeAsync` start the handler without moving any clock | S7 |
| 3. Waiting is bounded without polling | Policy: the wait is the shorter of the next due time and the idle bound; conformance, worker: no statement while idle, none for a locked due row (W7), two workers share a burst (W16) | S7 |
| 4. A claim is exclusive | Conformance: many claimers at once never return one item twice | S6 |
| 5. Every write of a holder is fenced | Conformance: every write with a reclaimed fence is refused | S6 |
| 6. A lease is kept alive | Conformance: a heartbeat moves the lease; an ended lease makes the item claimable and counts the attempt; policy: the lease's end | S6, S7 |
| 7. Retried, then given up | Policy: delay of each attempt, give up after the limit; conformance: retry, dead with reason, requeue | S9 |
| 8. Retry state lives in the item | Conformance: a new store and worker continue the attempts | S9 |
| 9. At least once | Conformance: of two holders of one item, only the current one completes | S6 |
| 10. Scope serializes | Conformance: no claim while an item of the scope is held, also under concurrent claimers | S11 |
| 11. Nothing grows forever | Conformance: bounded batches, never an item that is not finished or dead; policy: the wait includes the next expiry | S12 |
| 12. The database's clock decides | Review of the SQL: every comparison of a due time or a lease end uses the database's time function, and no provider sends a time of the worker | S5, S6, S14, S15 |

## Sprints

### Rules for every sprint

- **The process.** The [development process](process.md) applies; a sprint of Stage 1 has
  no implementation commit, because its checks are written with its contract.
- **Branches.** As [branches and releases](branches.md) says: `epic-1/sprint-<nn>-<name>`
  on the full and the refactoring track, `docs/` or `chore/` on the light one.
- **Models and effort.** Every agent is Opus 5.5 (`claude-opus-5-5`), at the effort of
  [Models and effort](process.md#models-and-effort); each brief names its implementer's.
- **The architect's review** runs once per stage, after its last sprint is merged, as the
  first task of the next stage's coordinator, and reads the whole code base (the owner,
  29 November 2026; in Stage 1 it followed S1 and S4). A refactoring sprint named after that
  sprint (S7R after S7) exists only when an entry of its list was taken; it has a refactorer
  at `high`, and its brief says that KISS holds there as everywhere. In Stage 1, by the
  owner's decision of 27 November 2026, S4 ran beside S3, each in a checkout of its own and
  merged in turn.
- **Stages and their contracts.** The contract of Stage 1 is written out below and is
  approved with this plan. For a later stage the briefs say what the sprint must achieve and
  the cases that prove it, not how its SQL or its loop is built; before the stage begins,
  the planner goes through the [open questions](open-questions.md), writes the internal
  types and any public change into its briefs, an independent reviewer reviews them, and the
  owner approves the public part. The coordinator approves internal contracts.
- **To read, for every sprint:** `AGENTS.md`, the [concept](../concept.md), the
  [development process](process.md) and [branches and releases](branches.md), as they
  stand on `main` when the sprint starts; this plan as the owner approved it, with
  [The study](#the-study), [Where the concept is silent](#where-the-concept-is-silent) and
  the owner's answers to its questions; `docs/storage.md` as the last sprint left it. A
  brief names what it needs beyond these.
- **Tests.** xUnit.net v3 (`xunit.v3`) on Microsoft.Testing.Platform, as in Moltaro.Signals;
  S1 names the runner in `src/global.json`. The fake clock is `FakeTimeProvider` of
  `Microsoft.Extensions.TimeProvider.Testing`. A test waits for an observed event and never
  sleeps. A `SignalHost` of a test or a sample listens on the loopback address, port 0, with
  a token generated at run time. A test of a behavior that is not implemented yet is skipped
  with the one shared reason, `"Not implemented yet."`, a constant of
  `Moltaro.Work.TestSupport`, which S2 creates; S1 skips nothing. A folder of a test project
  is one area of behavior, so that a sprint un-skips whole folders.
- **Databases.** A provider's test project needs its database and fails, never skips,
  without it. It reads a connection string from `MOLTARO_WORK_POSTGRESQL`,
  `MOLTARO_WORK_SQLSERVER` or `MOLTARO_WORK_MYSQL`, to a server where it may create
  databases: the suite of PostgreSQL and of SQL Server has one database per run, which every
  test shares, and MySQL's one database per test class, whose cases run one after another
  (S15); each is created with the provider's schema script and dropped at the end. Every test
  uses a queue of its own name, so tests share the database. A test moves the database's
  clock for its queue, never waits for it: the provider's test project shifts every time of
  the queue's items back through one statement of its own. Locally the databases run in
  containers of the images CI uses; no connection string is written into the repository
  except as PQ5 decides. The `windows` job of CI runs only the test projects that need no
  database.
- **Samples.** `Moltaro.Work.Samples` runs every sample in order with `dotnet run` and ends.
  From S2 the samples use PostgreSQL through `MOLTARO_WORK_POSTGRESQL`; started without it,
  the program says which variable to set and runs only the samples that need no database. A
  sample that reaches a member not implemented yet catches its `NotSupportedException`,
  prints `Stops here: <what> is not implemented yet.`, and the program goes on with the next
  sample. A sprint that makes a behavior work makes its sample run further. The owner
  evaluates the contracts mainly through the samples (27 November 2026): Stage 1 writes
  each in full, as the application will use it, and ends when he approves them with the
  contracts; no sprint of Stage 2 starts before. Each sample has a numbered folder, whose
  namespace is the folder's name without the number, as S2 writes into `AGENTS.md`:

  | Folder | Sample | Shows | Sprint |
  | --- | --- | --- | --- |
  | `01-Start` | `DeclaringQueues` | The class `Queues`, where every queue of the samples is declared once, among them one of each shape; a handler; and the refusal of a wrong name, without a database | S1, moved by S2, S4B |
  | `02-Enqueue` | `EnqueueInTransaction` | Sending: the store applies the schema with `ApplySchemaAsync`; then a business write and a coalescing enqueue in one transaction, which the application commits before `WakeAsync` wakes the workers | S2, S4A |
  | `03-Worker` | `WorkerWithoutHost` | Receiving without a host: a handler and a `WorkWorker` over an in-process `SignalHost` handle what a commit sent, then stop | S4 |
  | `04-GenericHost` | `GenericHostWorker` | Receiving in a generic host: `AddSignalHost`, `AddWork` and `AddWorkWorker`, the schema applied through the container's `IWorkStore` before the start, an enqueue after the start, and a handler that stops the application | S4, S4A |
  | `05-Retries` | `RetriesAndRequeue` | Over two coalescing queues, waiting for `AttemptEnded`: a handler that asks for a retry with a reason and gives an item up with one, a handler that throws until its item is dead after its attempt limit, and its requeue | S4, S4A, S4B |
  | `06-LogsAndRuns` | `LogsAndRuns` | A log item with its payload, a run with a key enqueued twice, the second reporting `KeyActive`, and the run kept finished | S4, S4B |
  | `07-Scopes` | `ScopedItems` | A scoped run queue: one import per customer at a time, two of one customer one after another in no promised order, one of another customer beside them | S4, S4B |
  | `08-Deployment` | `TwoProcesses` | Two generic hosts as two processes: a worker service with the one reachable `AddSignalHost`, `AddWork` and `AddWorkWorker`, and a web application with `AddSignalClient` and `AddWork` that enqueues | S4B; runs in S7 |
  | `09-EfCore` | `EnqueueWithEfCore` | An EF Core `DbContext` with an execution strategy: a unit of work that begins its transaction, joins it once, passes the `WorkTransaction` along, saves, enqueues, commits and wakes | S4B; runs in S5 |
  | `10-Recurring` | `RecurringWork` | A coalescing queue whose handler enqueues its own key with a delay, so that the mark to run again brings the next run | S4B; runs in S7 |
  | `11-Metrics` | `CollectingMetrics` | The counters and gauges of `WorkMetrics`, collected by OpenTelemetry's in-memory exporter with `AddMeter(WorkMetrics.MeterName)` and printed | S12 |
- **Documents.** In the documents step the coordinator brings `README.md`, the concept,
  `docs/storage.md` and the explanations up to what exists, as `AGENTS.md` and the process
  say. The concept is edited only as an answer of the owner says; S1 makes the edits that
  the owner's answers to this plan's questions require in the concept and in `AGENTS.md`,
  as the owner words them.

### Order

```text
Stage 1 (contract)      S1 core ── S2 PostgreSQL schema ── S3 SQL Server and MySQL schemas ── S4 hosting, samples ── S4A commit, schema ── S4B API review
Stage 2 (thinnest path) S5 coalescing enqueue ── S6 claim, lease, fence ── S7 worker and hosting
Stage 3 (widen)         S9 retries, logs and runs ── S11 scopes ── S12 retention and metrics
Stage 4 (providers)     S14 SQL Server ── S15 MySQL
Stage 5 (release)       S16 measurements and explanations ── S18 release 0.1.0
```

Stage 1 is split by package, each schema with its provider, so that a schema is reviewed
with the facts of its database. Stage 2 is split by zone: the write in the caller's
transaction, the claim and its fence, the loop on top of them with its hosting. Stage 3
widens on PostgreSQL alone, so that each mechanism is designed and reviewed once before
Stage 4 writes it for two more databases against a finished conformance suite. By the
owner's decision of 29 November 2026, S8, S10, S13 and S17 are merged into the sprint before
each; their numbers stay in the Status table, so that a reference to them leads to that
sprint.

### Status

| Sprint | Result | Track | Status |
| --- | --- | --- | --- |
| S1 | The core contract and the test lane | Full | Done, in three review rounds |
| S1R | The architect's list after S1 | Refactoring | Done, in two review rounds |
| S2 | The PostgreSQL provider contract and schema | Full | Done, in two review rounds |
| S3 | The SQL Server and MySQL provider contracts and schemas | Full | Done, in two review rounds |
| S4 | The hosting contract and the samples | Full | Done, in three review rounds |
| S4A | The commit and the schema, after the owner's reading of samples 01 and 02 | Full | Done, in two review rounds |
| S4B | The API review: outcomes, results, timeouts, keys and samples | Full | Done, in two review rounds |
| S5 | Coalescing enqueue, the wake and the schema, on PostgreSQL | Full | Done, in two review rounds |
| S6 | Claim, lease, heartbeat and fenced completion | Full | Done, in three review rounds, with a breaker |
| S7 | The worker and its hosting | Full | Done, in three review rounds and a check of one fix after them, with a breaker |
| S7R | The architect's list after Stage 2 | Refactoring | Done, its review found no P1, P2 or P3 |
| S8 | Merged into S7 | — | — |
| S9 | Retries, dead items, release and requeue; logs and runs | Full | Done, in one review round, with a breaker |
| S10 | Merged into S9 | — | — |
| S11 | Scopes | Full | Done, in three review rounds, with a breaker |
| S12 | Retention and metrics | Full | Done, in three review rounds and a check of one change after them, with a breaker |
| S12R | The architect's list after Stage 3 | Refactoring | Done, in two review rounds, with a breaker |
| S13 | Merged into S12 | — | — |
| S14 | The SQL Server provider | Full | Done, in three review rounds, with a breaker |
| S15 | The MySQL provider | Full | Done, in three review rounds, with a breaker |
| S15R | The architect's list after Stage 4 | Refactoring | Done, in one review round |
| S15A | MySQL's joins to the tables of scopes and keys, its schema script run as it is, and a probe of PostgreSQL's cancellations | Full | Done, in two review rounds, with a breaker |
| S16 | The measurements and the explanations | Light | Done, in three review rounds |
| S16A | The index of scoped queues, on all three providers, whose scoped claim met the owner's rule in S16 | Full | Done, in two review rounds, with a breaker |
| S17 | Merged into S16 | — | — |
| S18 | The release of 0.1.0 | Light | Brief completed |

A sprint of Stages 2–5 starts only once its stage's contract is approved.

## Stage 1: the public contract

Approved with this plan. Its four sprints, and S4A after the owner's reading of samples 01
and 02, create the five packages and the whole public .NET contract with its documentation,
the schema of each database, the samples, and the tests of every check that needs no
implementation. Every other entry point throws
`NotSupportedException` until the sprint named with it. A name, a signature or a behavior
that is not written here goes back to the planner.

### Rules for every public member

Every member's XML documentation states the rules below that apply to it, in its own
words or by pointing to the type that states them.

- **Threads.** Every public member may be called from any thread at any time, except where
  it says otherwise: a `WorkTransaction` is used by one caller at a time, as its
  `DbTransaction` is, and `WorkWorker.RunAsync` runs once.
- **Errors.** An argument error is thrown by the call, before anything happens:
  `ArgumentNullException` for a `null` argument that is never allowed,
  `ArgumentOutOfRangeException` for a number or a `TimeSpan` outside its range,
  `ArgumentException` for any other wrong value, a `null` that another argument's rule
  forbids and a required option left `null` included; `ParamName` is the parameter's name,
  or the property's name for an option. `InvalidOperationException` for a misuse is thrown
  by the call. `NotSupportedException` is thrown by the call, after the argument checks,
  until the member's sprint. A failure of the operation — the driver's `DbException`,
  `OperationCanceledException` — is reported by the returned task.
- **Cancellation.** A token that is already cancelled, once the argument checks passed,
  gives a cancelled task before anything else, `NotSupportedException` included, and
  nothing is written. A task whose token is cancelled later ends cancelled, except once its
  work is done: the task of `WorkWorker.RunAsync`, whose token is its stop, and that of
  `RequeueAsync` once its transaction committed, whose set of the signal does not take the
  caller's token, complete. `WorkTransaction.WakeAsync` writes nothing: a token already
  cancelled sets nothing, and a later cancellation ends its wait for the sets.
- **Results.** Expected outcomes are results, not exceptions. The value 0 of a result enum
  is never returned, so a `default` result claims nothing.
- **Options** are plain classes with settable properties and defaults. The constructor
  that takes them validates and copies them; a later change of the options object has no
  effect. A `TimeSpan` of `WorkQueueOptions` is greater than zero and at most 3650 days; a
  `TimeSpan` of `WorkWorkerOptions` is greater than zero and at most
  `TimeSpan.FromMilliseconds(uint.MaxValue - 1)`, the longest timer of `TimeProvider`.
- **Names.** A queue name is 1 to 100 characters, each one of `A–Z a–z 0–9 _ -`. A key or a
  scope is 1 to 200 characters (`string.Length`), contains no control character
  (`char.IsControl`) and no unpaired surrogate, and does not end with a space (W15). A
  payload is any string without U+0000 or an unpaired surrogate (W4). All of them compare
  exactly, case included.
- **Time.** Due times and lease ends are the database's (rule 12, W5–W7). A worker's own
  timers use the `TimeProvider` of its client, from S4 (Q6).

### S1 · The core contract and the test lane

**Track:** full · **Branch:** `epic-1/sprint-01-core-contract` · **Implementer:** Opus 5.5,
`high` · **Needs:** the owner's approval of this plan.

- **Goal.** The package `Moltaro.Work` exists with the whole contract of an application and
  of a provider, documented; its checks work; `dotnet test` runs the first tests.
- **Projects.**
  - `Moltaro.Work`: packed, with a package description and `GenerateDocumentationFile`;
    references the package `Moltaro.Signals` 0.1.0 and nothing else;
    `InternalsVisibleTo Moltaro.Work.Tests`. Every public type is in the namespace
    `Moltaro.Work`, in the project's root folder: the contract of the application and the
    provider contract use each other's types, so one namespace keeps the dependencies of
    folders in one direction (principle 12). Internal folders come with later sprints;
    the decision component of S7 depends on nothing of the library, and the root uses it.
  - `Moltaro.Work.Tests`: not packed; references `Moltaro.Work`.
  - `Moltaro.Work.Samples`: not packed; a console program; references `Moltaro.Work`.
  - `src/global.json` gains `"test": { "runner": "Microsoft.Testing.Platform" }`;
    `Directory.Packages.props` gains `Moltaro.Signals` 0.1.0 and `xunit.v3`; all three
    projects go into `Moltaro.Work.slnx`.
- **Contract, namespace `Moltaro.Work`.** The application's part and the provider contract,
  as commit `60b921e` holds them; the code and [Changes of the contract](#changes-of-the-contract)
  say what they are now.
- **What each member checks, does and documents.**
  - `WorkShapeEnum`: each value documents its row of the concept's table, with W2–W4 and
    the answers to PQ1 and PQ2: what one item is per, what an enqueue does while one waits
    and while one is held, and what becomes of it after success.
  - `WorkQueue(...)`: `name` `null` → `ArgumentNullException`; breaks the rule →
    `ArgumentException`; `shape` undefined → `ArgumentOutOfRangeException`; `options`
    `null` means the defaults; each option out of range → `ArgumentOutOfRangeException`,
    `MaxRetryDelay` below `RetryDelay` → `ArgumentException` (`ParamName`
    `MaxRetryDelay`). The type documents: a queue is a declaration, with no database
    behind it; a name means one queue, which every process declares with the same shape
    and options, and the library cannot check that across processes; its signal key and
    group (W11); what each property means: `AttemptLimit` the most attempts before the item
    is dead, `RetryDelay` the delay after the first failed attempt, doubling after each
    one up to `MaxRetryDelay`, `Retention` how long dead items and finished runs are kept,
    `Scoped` whether items may carry a scope (rule 10).
  - `WorkClient(...)`: `null` arguments → `ArgumentNullException`. `Join` returns a new
    `WorkTransaction` at once; `null` → `ArgumentNullException`; it neither reads nor
    changes the transaction. `RequeueAsync`: `queue` `null` → `ArgumentNullException`,
    `itemId` below 1 → `ArgumentOutOfRangeException`; then `NotSupportedException` until
    S9; documents W8 and each status.
  - `WorkTransaction.EnqueueAsync`: checks in this order, each before the store is called:
    `queue` `null` → `ArgumentNullException`; after `CommitAsync` was called, or after an
    enqueue of this transaction whose task faulted or was cancelled once the store was
    called, or when `transaction.Connection` is `null` because
    the transaction ended → `InvalidOperationException`; for a coalescing queue `key` `null`
    → `ArgumentException` (`key`) and a `payload` → `ArgumentException` (`payload`); a `key`
    or `scope` that breaks the rule → `ArgumentException`; a `scope` on a queue that is not
    `Scoped` → `ArgumentException` (`scope`); a `payload` that breaks its rule →
    `ArgumentException`; a token already cancelled → a cancelled task. Then it calls
    `IWorkStore.EnqueueAsync` with the arguments unchanged, returns its result and remembers
    the queue for `CommitAsync`. Documents: the item exists only if the transaction commits
    (rule 1); `dueAt` as W5; the result's statuses; the errors of W10, and that the caller
    then rolls back and retries: once an enqueue's task failed, the database may have undone
    that statement alone, so the transaction takes no more enqueues and no `CommitAsync`,
    which would keep the write without its item.
  - `WorkTransaction.CommitAsync`: a second call, the first counting whatever its outcome,
    or a call after such a failed enqueue → `InvalidOperationException`; then
    `NotSupportedException` until S5. Documents: it commits the transaction; only after the
    commit succeeded it sets the signal of every queue enqueued into, once each (rule 2,
    W11); an exception of the commit propagates and nothing is set; once committed it
    reports nothing about the sets, because a set that is lost or fails is covered by
    `Joined` after a reconnect and by the idle bound (rule 3); a rollback is the caller's,
    on its `DbTransaction`.
  - `WorkEnqueueResult`, `WorkEnqueueStatusEnum`: `Added` — an item became waiting that was
    not waiting or held before: a new item, or a dead coalescing item revived (PQ1);
    `Coalesced` — an item already waiting or held absorbed the enqueue (W2, W3).
    `ItemId` is the id of the added item or of the one that absorbed it.
  - `WorkRequeueStatusEnum`: `Requeued`; `NotDead` — no dead item with that id in that
    queue; `KeyActive` — the dead log or run item's key belongs to an active item (W8).
  - `IWorkHandler`: documents rule 9 (it may run more than once for an item and is
    written to be idempotent); that an exception is a failure and `Retry` asks for one
    (W13); that a returned value that is not defined counts as a failure; that the token
    is cancelled when the worker stops (W9) or when the lease is lost, and that the item's
    outcome is written by the worker after the handler returns.
  - `WorkItem(...)`: `queue` `null` → `ArgumentNullException`; `id` or `attempt` below 1 →
    `ArgumentOutOfRangeException`; nothing else is checked, because a provider creates it
    from a row. `Attempt` is 1 for the first claim and counts every claim, a lost lease
    included (rule 6), but not one a release gave back (PQ7).
  - `WorkWorkerOptions`: each property documents its default and its range; `Lanes` is the
    number of handlers that run at once and the size of every claim (W14); `LeaseDuration`
    the lease each claim and heartbeat sets; `HeartbeatInterval` above half of
    `LeaseDuration` → `ArgumentException` (`ParamName` `HeartbeatInterval`), so that one
    late heartbeat does not lose the lease; `IdleBound` as rule 3; `FailureDelay` as W12;
    `RetentionBatchSize` the most items one delete removes; `TimeProvider` `null` →
    `ArgumentException`, and it has to be the clock of the `ISignals` of the client (W6).
  - `WorkWorker(...)`: `null` `client`, `queue` or `handler` → `ArgumentNullException`;
    options as above. `RunAsync`: a second call → `InvalidOperationException`; then
    `NotSupportedException` until S7. Documents: it first calls
    `IWorkStore.CheckDatabaseAsync`, and its `InvalidOperationException` ends the run; it
    subscribes as W11, claims, runs the handlers on its lanes, heartbeats, writes each
    outcome, waits as rule 3, W6, W7 and W16 say; its task completes when `stoppingToken` is
    cancelled and every handler has ended, each outcome written once and a failed write
    leaving its item to its lease (W9); it never ends on a database error (W12), but a
    `WaitAsync` that fails other than by the stop's cancellation ends it with that
    exception, after the stop, because the worker could then wait for nothing. `Failed` is
    raised on the worker's loop, never under a lock, once for every statement of the worker
    that failed, before the worker waits `FailureDelay`. Every subscriber is called on its
    own, in the order of subscription, also when an earlier one threw (the owner,
    27 November 2026). A raise in which a subscriber threw is the last: the worker stops
    and raises `Failed` no more, and `RunAsync` ends after the stop with that raise's
    exception, or with an `AggregateException` of that raise's exceptions when more than one
    subscriber threw.
  - `IWorkStore`: documents that it is the provider contract, implemented once per
    database; that every method may be called concurrently; that the core calls it only
    with arguments it has checked, so an implementation checks only what the core cannot,
    such as the type of the transaction's connection (`ArgumentException`);
    `EnqueueAsync` runs on `transaction.Connection` inside `transaction`, and every other
    method on a connection and a transaction of its own at the isolation the provider
    names; each method's effect, in the words of `docs/storage.md`; that a fenced write
    returns `false` when the claim's fence is not the item's current one, and writes
    nothing then; that `HeartbeatAsync` returns the claims it refused; `ReleaseAsync` as
    PQ7 (b); that
    `CheckDatabaseAsync` throws `InvalidOperationException` naming the schema version it
    found and the one it needs, or the database setting that is off.
  - `WorkClaim(...)`: `item` `null` → `ArgumentNullException`; `fence` below 1 →
    `ArgumentOutOfRangeException`. `WorkNextDue`: each value is a duration computed by the
    database from its now, zero when already reached, `null` when there is none (W6, W7).
- **To read.** [Concept](../concept.md) §2–§5 and §9; the public contract of
  Moltaro.Signals 0.1.0 at its tag `v0.1.0`: `ISignals`, `ISignalSubscription`, `SignalHost`.
- **Acceptance.** Tests that pass, a folder per area:
  - `Queues`: the name rule at its edges (empty, 100 and 101 characters, `.`, a space, a
    letter outside ASCII); an undefined shape; every option at and beyond each end of its
    range with its `ParamName`; `MaxRetryDelay` below `RetryDelay`; `null` options give the
    defaults; changing the options after the constructor changes nothing.
  - `Enqueue`: every check of `EnqueueAsync` in its order, and that the store is not called
    when one fails; that valid arguments reach the store unchanged; `Join(null)`. The test
    project has a `DbTransaction` and a `DbConnection` of its own that touch no database,
    and an `IWorkStore`
    that records its calls and throws for everything else; the client's `ISignals` is an
    in-process `SignalHost`.
  - `Workers`: the checks of `WorkWorker`, `WorkWorkerOptions`, `WorkItem` and `WorkClaim`,
    with `HeartbeatInterval` at and above half of `LeaseDuration`.
  - `Dependencies`: `Moltaro.Work` references only assemblies of .NET and `Moltaro.Signals`
    (principle 12).

  No test is skipped in S1: what is not implemented has its tests in the sprint that
  needs a database. The sample `DeclaringQueues` declares one queue of each shape and a
  handler, prints their settings, shows the `ArgumentException` of a wrong name, and
  stops, saying that enqueueing needs the PostgreSQL provider of S2. The documents step
  corrects every sentence of `AGENTS.md`, `README.md`, `docs/README.md` and the work README
  that says that no code exists or that the solution is empty, and makes the edits of the
  owner's answers (Rules for every sprint, "Documents").
- **Out of scope.** Providers, hosting, every behavior beyond the checks, the decision
  component, `docs/storage.md`.

### S1R · The architect's list after S1

**Track:** refactoring · **Branch:** `epic-1/sprint-01r-refactoring` · **Refactorer:**
Opus 5.5, `high` · **Needs:** S1.

- **Goal.** The four entries below, taken from the architect's review after S1, each its
  own commit with the build and every test green after it. No behavior, public member or
  public documentation changes, and no assertion except as entry 1 says.
- **KISS** (`AGENTS.md`, "Keep It Simple") holds here as everywhere. A change that makes the
  code larger, more abstract or more general than today's case needs is not a refactoring.
- **Entries**, each with what stays unchanged.
  1. **A check proven by a cancelled task.** The helper `CallCommit()` of
     `src/Moltaro.Work.Tests/Enqueue/EnqueueTests.cs`, used by
     `A_null_queue_is_refused_first`,
     `An_enqueue_after_CommitAsync_was_called_is_refused_before_the_arguments_are_checked`
     and the two tests `…_leaves_the_transaction_open_for_enqueues_and_the_commit`, and
     the first call of `A_second_run_is_refused` in
     `src/Moltaro.Work.Tests/Workers/WorkWorkerTests.cs`, pass an already-cancelled token
     and assert a cancelled task, as `CommitTests` does, instead of
     `NotSupportedException`. By the cancellation rule such a call passes the
     checks, counts and gives a cancelled task in every stage, so these tests hold when S5
     implements `CommitAsync` and S7 `RunAsync`. The coordinator agreed to this change of
     the assertions' form; the commit says why. Unchanged: what each test states, and the
     two `…_is_not_supported_yet` tests, which state the stage.
  2. **`src/Moltaro.Work/WorkChecks.cs`.** Its comment says what its rules share: the
     schemas rely on those of names, keys, scopes and payloads (column lengths, binary
     collations, text without U+0000), and the queue and the worker share the checks of
     options. `MaxQueueNameLength` and `MaxKeyLength` become `private`. Unchanged: every
     check, its message and its `ParamName`.
  3. **`WorkTransaction.EnqueueAsync`.** Its two consecutive `if (scope is not null)` blocks
     become one, the scope's rule checked before the queue's `Scoped`. Unchanged: the order
     of the checks, which `EnqueueTests` states, and the catch around the store's call,
     which S2 removes.
  4. **`WorkItemTests.An_item_checks_nothing_of_its_key_scope_and_payload`** is named for
     what it shows, for example `An_item_keeps_a_null_key_scope_and_payload`. Unchanged: its
     assertions.
- **To read.** [The refactoring sprint](process.md#the-refactoring-sprint); S1's brief.
- **Acceptance.** From `src`, `dotnet build`, `dotnet test` and
  `dotnet format --verify-no-changes` pass after each commit; no test is removed; the
  sample runs as before. No entry touches a measured path.
- **Out of scope.** What the review joined to S2, S3, S5 and S7; `README.md`, whose "dead
  letters" a light-track change fixes; a reason for the 3650 days of `WorkQueueOptions`,
  which no record gives.

### S2 · The PostgreSQL provider contract and schema

**Track:** full · **Branch:** `epic-1/sprint-02-postgresql-schema` · **Implementer:** Opus
5.5, `xhigh` · **Needs:** S1R.

- **Goal.** The package `Moltaro.Work.PostgreSql` exists with its store, refusing, and the
  schema script of version 1, which applies to a real PostgreSQL in CI;
  `docs/storage.md` says what the provider contract does and what the schema is; the
  conformance suite exists as a frame whose cases are skipped.
- **Projects.**
  - `Moltaro.Work.PostgreSql`: packed, with a description and `GenerateDocumentationFile`;
    references `Moltaro.Work` and `Npgsql`; the script is the embedded resource
    `Schema/version-1.sql`.
  - `Moltaro.Work.TestSupport`: not packed and no test project; references `Moltaro.Work`
    and `xunit.v3.extensibility.core` for the attributes, not a runner. It holds the
    shared skip reason; folder `Conformance` holds the suite, as PQ6 (a). It takes from
    `Moltaro.Work.Tests`, which then references it, `FakeDbConnection`, with a
    `DbDataSource` over it for the constructor checks of S2 and S3 and a message that no
    longer names the core, and the filter of `DependencyTests`, as one helper with which
    each test project asserts its own set.
  - `Moltaro.Work.PostgreSql.Tests`: not packed; references the provider and TestSupport.
  - CI: the `build` job and the job of Publish gain the service container `postgres:15`
    with a health check and `MOLTARO_WORK_POSTGRESQL`, so that the tag's tests pass too; the
    `windows` job runs `Moltaro.Work.Tests` only. S2 records X1 as PQ5 says. The samples
    gain a reference to the provider.
- **Contract, namespace `Moltaro.Work.PostgreSql`.**

  ```csharp
  public sealed class PostgreSqlWorkStore : IWorkStore
  {
      public const int SchemaVersion = 1;
      public PostgreSqlWorkStore(DbDataSource dataSource);
      public static string SchemaScript { get; }
      // Every member of IWorkStore, documented as the provider contract says.
  }
  ```

  - The constructor: `null` → `ArgumentNullException`; a data source whose connections
    are not `NpgsqlConnection` → `ArgumentException` (it creates one connection to see,
    opens nothing, and disposes it). It keeps the data source, which the application owns
    and disposes.
  - `SchemaScript` returns the text of version 1 from the first sprint on.
  - Each member of `IWorkStore` throws `NotSupportedException` until its sprint:
    `EnqueueAsync` S5 for a coalescing queue, S9 for a log or run queue, S11 with a scope;
    `ClaimAsync` S6, S11 for a scoped queue; `HeartbeatAsync` S6; `CompleteAsync` S6 for a
    coalescing item, S9 for a log or run item; `CheckDatabaseAsync` S5; `GetNextDueAsync` S7,
    S11 for a scoped queue; `RetryAsync`, `GiveUpAsync`, `ReleaseAsync` and `RequeueAsync`
    S9; `DeleteExpiredAsync` S12.
  - Its members of `IWorkStore` carry `/// <inheritdoc/>`, and the type documents only the
    provider's own facts: PostgreSQL 15 or later, the oldest release supported on
    26 November 2026, with a database encoding of UTF8, which `CheckDatabaseAsync` checks
    with the schema version; its own transactions run at READ COMMITTED, which it sets on each; the
    caller's transaction may run at any isolation, and at REPEATABLE READ or SERIALIZABLE an
    enqueue that meets a concurrent change of its key fails with `serialization_failure`
    (40001), and any enqueue may fail with `deadlock_detected` (40P01), both as
    `PostgresException` (W10).
- **In `Moltaro.Work`**, from the architect's review after S1. The `<returns>` of the five
  fenced writes of `IWorkStore` say "held, with the claim's fence", as its remarks and
  `docs/storage.md` do. `WorkTransaction.EnqueueAsync` no longer catches what
  `IWorkStore.EnqueueAsync` throws by the call: only an enqueue whose task faulted or was
  cancelled closes the transaction, as S1's brief says, and the provider's
  `ArgumentException` for a connection of another database, which it now documents, leaves
  the transaction open, as the core's own argument errors do. S2 lists this under
  [Changes of the contract](#changes-of-the-contract).
- **The schema, version 1.** `Schema/version-1.sql`, the one copy of the schema by the
  owner's decision of 29 November 2026; [`docs/storage.md`](../storage.md#the-schema-version-1)
  says what it means, once for all three databases.
- **`docs/storage.md`.** Written by this sprint: what each operation of `IWorkStore` does to an
  item, per state and shape; what the schema means; for PostgreSQL its script, minimum
  version, isolation and the errors of an enqueue. It carries the schema version. PQ4 (a)
  makes it the contract an application reads runs by.
- **To read.** [The study](#the-study) and this plan's W1–W16; the PostgreSQL documentation
  of `INSERT … ON CONFLICT`, partial indexes, `SELECT … FOR UPDATE SKIP LOCKED` and its
  date and time functions.
- **Acceptance.** Tests that pass, on PostgreSQL in CI:
  - the script applies to an empty database, and `moltaro_work_schema` then holds 1, which
    is `SchemaVersion`;
  - the constructor's checks, with a data source of the test project that is not Npgsql's;
  - `Moltaro.Work.PostgreSql` references only assemblies of .NET, `Moltaro.Work` and
    Npgsql.

  In `Moltaro.Work.Tests`, area `Enqueue`: an enqueue whose store throws by the call leaves
  the transaction open for enqueues and the commit.

  The conformance suite's frame: an abstract `ConformanceDatabase` in TestSupport that a
  provider's test project derives, with `CreateStore()`, `OpenConnectionAsync(…)` and
  `MoveClockAsync(WorkQueue queue, TimeSpan by)`, which shifts every time of the queue's
  rows back by `by`; and one abstract test class per area — `Enqueue`, `Claims`, `Worker`,
  `Retries`, `Shapes`, `Scopes`, `Retention` — each derived by
  `Moltaro.Work.PostgreSql.Tests`. Each area holds, skipped, the cases of
  [Rules and their tests](#rules-and-their-tests) that name its sprint, except the area
  `Worker`, which S7 fills; later sprints add the cases of their briefs.

  The samples, as [Rules for every sprint](#rules-for-every-sprint), "Samples", lists them:
  `DeclaringQueues` moves into `01-Start`, without its closing remark about S2, and
  `02-Enqueue` is written; started without `MOLTARO_WORK_POSTGRESQL`, the program says
  which variable to set and runs only `01-Start`, which needs no database. S2 adds to
  "Tests And Samples" of `AGENTS.md`: "**Samples are read in order.** Each sample of
  `Moltaro.Work.Samples` has a folder of its own, numbered from `01` so that the folders
  sort in the order they are read, such as `01-Start`. Its namespace is the folder's name
  without the number, `Moltaro.Work.Samples.Start`, because a C# name cannot start with a
  digit. `Program.cs` runs the samples in that order."
- **Out of scope.** Any SQL besides the script and the test project's clock statement; the
  other providers.

### S3 · The SQL Server and MySQL provider contracts and schemas

**Track:** full · **Branch:** `epic-1/sprint-03-sqlserver-mysql-schemas` · **Implementer:**
Opus 5.5, `xhigh` · **Needs:** S2.

- **Goal.** The packages `Moltaro.Work.SqlServer` and `Moltaro.Work.MySql` exist, refusing,
  with schema scripts of version 1 that mean what S2's does and apply to the real databases
  in CI; `docs/storage.md` covers them.
- **Projects.** Both packed, as S2's, referencing `Moltaro.Work` and
  `Microsoft.Data.SqlClient` or `MySqlConnector`; `Moltaro.Work.SqlServer.Tests` and
  `Moltaro.Work.MySql.Tests` as S2's. The `build` job and the job of Publish gain the
  service containers `mcr.microsoft.com/mssql/server:2019-latest` and `mysql:8.4`, with
  their variables; the SQL Server test project turns READ_COMMITTED_SNAPSHOT on in the
  database it creates. The two workflows keep their services each: Publish packs the very
  build it tested, with the tag's version, which a reused CI job would not (the architect's
  review after S2, entry 3, refused).
- **Contract.**

  ```csharp
  namespace Moltaro.Work.SqlServer;

  public sealed class SqlServerWorkStore : IWorkStore
  {
      public const int SchemaVersion = 1;
      public SqlServerWorkStore(DbDataSource dataSource);   // SqlClientFactory.Instance.CreateDataSource(…)
      public static string SchemaScript { get; }
  }
  ```

  ```csharp
  namespace Moltaro.Work.MySql;

  public sealed class MySqlWorkStore : IWorkStore
  {
      public const int SchemaVersion = 1;
      public MySqlWorkStore(DbDataSource dataSource);       // a MySqlDataSource
      public static string SchemaScript { get; }
  }
  ```

  Constructors, `SchemaScript` and the `/// <inheritdoc/>` of the members as S2's, with
  `SqlConnection` and `MySqlConnection`.
  Every member of `IWorkStore` throws `NotSupportedException` until S14 or S15.
  - `SqlServerWorkStore` documents: SQL Server 2019 or later, or Azure SQL Database; the
    database needs READ_COMMITTED_SNAPSHOT ON, which `CheckDatabaseAsync` checks before a
    worker runs, because without it candidate reads deadlock with claims; its claims read
    with `UPDLOCK, READPAST`, because under that setting a plain read does not skip locked
    rows; its own transactions run at READ COMMITTED; at the caller's isolation an enqueue
    may fail as a deadlock victim (1205), and under SNAPSHOT with an update conflict (3960),
    both as `SqlException` (W10); once the token of any of its operations is cancelled, a
    failure of the driver ends the task cancelled, with the driver's exception as its inner
    one, because Microsoft.Data.SqlClient reports the cancellation of a command it sent as
    a `SqlException` of error number 0, "Operation cancelled by user.", and of one not yet
    sent as an `InvalidOperationException`: that is the caller's cancellation, not a
    database error of W10 (Q4), and S14 holds it with shared cases, an enqueue and a completion
    that wait for another transaction's lock and whose token is then cancelled; every
    session that changes the tables, a caller's
    included, needs the SET options of filtered indexes — ANSI_NULLS, ANSI_PADDING,
    ANSI_WARNINGS, ARITHABORT, CONCAT_NULL_YIELDS_NULL and QUOTED_IDENTIFIER ON,
    NUMERIC_ROUNDABORT OFF — which SqlClient's defaults meet at a compatibility level of
    90 or higher; the script sets them itself, because `sqlcmd` leaves QUOTED_IDENTIFIER
    OFF; lock escalation is off for the item table, so that a large claim or delete never
    locks every queue.
  - `MySqlWorkStore` documents: MySQL 8.4 or later with InnoDB and row-based binary
    logging, because skip-locked reads are unsafe for statement-based replication; MariaDB
    is not supported; its own transactions run at READ COMMITTED, which it sets on each; at
    any isolation, concurrent enqueues of one key in callers' transactions can deadlock
    (1213) or wait out `innodb_lock_wait_timeout` (1205), as `MySqlException` (W10), as the
    review of S3 corrected.
- **The schemas, version 1.** `Schema/version-1.sql` of each, meaning what S2's does, with the
  primary key of `moltaro_work_schema` that "Changes of the contract" adds to all three
  scripts; [`docs/storage.md`](../storage.md) says where each database differs.
- **To read.** S2's brief and `docs/storage.md` as S2 left it.
- **Acceptance.** For each of the two, as S2's: the script applies and records 1, the
  constructor's checks, the references (`Microsoft.Data.SqlClient` or `MySqlConnector`),
  and the suite's areas derived and skipped. Every test of the three provider projects runs
  in the `build` job. Conformance, area `Enqueue`, not skipped because each store checks
  it from its contract on: an enqueue on a transaction of another database is refused by
  the call with `ArgumentException` (`transaction`); `FakeDbTransaction` moves to the
  `Doubles` of TestSupport for it.
- **Documents**, from the architect's review after S2: `README.md` "Status" alone says what
  exists, and `AGENTS.md` keeps only its pointer to it; `docs/work/README.md` points to
  `src/Moltaro.Work.slnx` for the projects; `docs/storage.md` and `docs/README.md` call
  what is not built planned, without sprint numbers; "Layout" of `AGENTS.md` gains its
  missing `Moltaro.Work.TestSupport` row. By the owner's decision of 27 November 2026, concept
  §3 rule 5 and §4 name release and the check of the database, which PQ7 (b) and S1's
  contract gave the provider.
- **Out of scope.** Any SQL besides the scripts and the test projects' clock statements.

### S4 · The hosting contract and the samples

**Track:** full · **Branch:** `epic-1/sprint-04-hosting-contract` · **Implementer:** Opus
5.5, `high` · **Needs:** S2; runs beside S3 (Rules for every sprint, "The architect's review").

- **Goal.** The package `Moltaro.Work.Hosting` exists, refusing after its checks; the
  samples show the whole intended use and report where they stop; `dotnet pack` produces the
  five packages.
- **Projects.** `Moltaro.Work.Hosting`: packed, as the others; references `Moltaro.Work` and
  `Microsoft.Extensions.Hosting.Abstractions`. `Moltaro.Work.Hosting.Tests`: not packed;
  references it, TestSupport, `Microsoft.Extensions.Hosting` and
  `Moltaro.Signals.Hosting`. The samples gain references to the hosting package,
  `Moltaro.Signals.Hosting` and `Microsoft.Extensions.Hosting`. The
  `windows` job also runs `Moltaro.Work.Hosting.Tests`.
- **Contract, namespace `Moltaro.Work.Hosting`.**

  ```csharp
  public static class WorkServiceCollectionExtensions
  {
      public static IServiceCollection AddWork(this IServiceCollection services,
          Func<IServiceProvider, IWorkStore> createStore);

      public static IServiceCollection AddWorkWorker<THandler>(this IServiceCollection services,
          WorkQueue queue, Action<WorkWorkerOptions>? configure = null)
          where THandler : class, IWorkHandler;
  }
  ```

  - Both: a `null` argument that is not optional → `ArgumentNullException`; then
    `NotSupportedException` until S7.
  - `AddWork` documents: it registers the `IWorkStore` that `createStore` makes, once, and
    a `WorkClient` over it and the container's `ISignals`, both singletons; the client's
    clock is `TimeProvider.System`, the default clock of `Moltaro.Signals.Hosting` 0.1.0,
    so that it is the clock of that `ISignals` (W6), and an application that gives its
    `ISignals` another clock creates the `WorkClient` itself; the `ISignals` comes from
    `AddSignalHost` or `AddSignalClient` of `Moltaro.Signals.Hosting`, and a
    container without one fails when the client is resolved; the application owns and
    disposes what the store uses, such as its data source.
  - `AddWorkWorker<THandler>` documents: it registers `THandler` as scoped, unless it is
    registered already, and a hosted service that creates, when it is resolved, a
    `WorkWorker` of `queue` over the container's `WorkClient`, registered by `AddWork` or
    by the application itself (Q8), with the options `configure` fills; a container
    without a `WorkClient`, and wrong options, fail the start of the application. For
    every item it creates a scope of its own and resolves `THandler` in it. The worker runs
    from the start of the application until it stops, bounded by the host's shutdown
    timeout (W9). A second worker of a queue with the same name in one
    container → `ArgumentException` (`queue`), from S7. It writes these log lines through
    the container's `ILoggerFactory`, with the named values as structured properties and a
    message text that is not part of the contract: category `Moltaro.Work.WorkWorker`,
    Warning, when a handler threw, with `Queue`, `ItemId`, `Attempt` and the exception;
    the same category, Error, when the worker raised `Failed`, with `Queue` and the
    exception.
- **In `Moltaro.Work`**, in the contract commit: the clock of `WorkClient`, as the owner
  decided it (Q6) and [Changes of the contract](#changes-of-the-contract) lists it.
  `WorkWorkerOptions.TimeProvider` goes with its tests and documentation, and `WorkClient`
  documents its `timeProvider` as W6 says.
- **To read.** S1's brief; `SignalServiceCollectionExtensions` of `Moltaro.Signals.Hosting`
  0.1.0.
- **Acceptance.** Tests that pass: the argument checks of both methods; the references of
  `Moltaro.Work.Hosting` (assemblies of .NET, `Microsoft.Extensions.*.Abstractions`,
  `Moltaro.Work`, `Moltaro.Signals`); `dotnet pack -c Release` from `src` produces exactly the five
  packages. Skipped, folder `Registration`: the client resolves over the registered store
  and `ISignals`; a worker uses a `WorkClient` that the application registered without
  `AddWork`; a worker's handler runs in a scope of its own per item; a worker stops with
  the application after its handlers ended; a second worker of one queue is refused; the
  two log lines. The samples that [Rules for every sprint](#rules-for-every-sprint),
  "Samples", gives to S4 are written and stop where they refuse. 02 applies the schema, and
  the later samples rely on the order of `Program.cs` instead of applying it again; 05 to
  07 run in the frame of 03, a signal host, a client and a worker without a host, which
  `03-Worker` offers once; each sample uses queue names of its own, because all of them
  share one database across runs.
- **Out of scope.** Any behavior beyond the checks; overloads that bind options from
  configuration; health checks.

### S4A · The commit and the schema, after the owner's reading of samples 01 and 02

**Track:** full · **Branch:** `epic-1/sprint-04a-commit-and-schema` · **Implementer:** Opus
5.5, `xhigh` · **Needs:** S4 and the owner's decisions of 28 November 2026.

- **Goal.** The application commits its own transaction and then wakes the workers, and the
  provider applies its own schema, as [Changes of the contract](#changes-of-the-contract)
  lists them: in the contract, the documents and the samples.
- **Contract.** `WorkTransaction.WakeAsync(CancellationToken cancellationToken = default)`
  replaces `CommitAsync`; it checks nothing of the transaction and throws
  `NotSupportedException` until S5. `IWorkStore.ApplySchemaAsync(CancellationToken
  cancellationToken)`, which each provider refuses until S5, S14 or S15.
- **Acceptance.** Tests of `WakeAsync` replace those of `CommitAsync`; each provider's
  `ApplySchemaAsync` gives a cancelled task for a cancelled token and otherwise refuses; the
  conformance area `Schema`, skipped. Every sample commits, then wakes; 02 applies the schema
  through its store and 04 through the container's `IWorkStore`; 05 runs over two coalescing
  queues, its webhook story in one frame (the architect's entries 1 and 4 after Stage 1).
- **Out of scope.** Any implementation; an integration of a data access layer.

### S4B · The API review: outcomes, results, timeouts, keys and samples

**Track:** full, contract only · **Branch:** `epic-1/sprint-04b-api-review` · **Implementer:**
Opus 5.5, `xhigh` · **Needs:** S4A and the owner's acceptance of the API review of 29 November
2026.

- **Goal.** The recommendations of an independent review of the whole public contract, made
  from the side of an application developer and accepted by the owner on 29 November 2026, in
  the contract, the samples and the documents, as
  [Changes of the contract](#changes-of-the-contract) lists them under S4B.
- **Contract.** New members refuse with `NotSupportedException` after their checks, or are
  documented behavior of members that already refuse; checks that need no implementation work
  at once. The retention index of the version-1 scripts becomes `(queue, state, finished_at)`:
  on PostgreSQL 15 a batch of 100 expired finished runs behind 100 000 dead items not yet
  expired read 1024 buffers with the old index and 11 with the new one.
- **Not built**, by the owner's decision: an enqueue outside the application's transaction, a
  non-goal of the concept; first-in-first-out order inside a scope; the shape of a queue stored
  with each item.
- **Acceptance.** Tests of every check that works now; skipped cases for the sprints that the
  list names; every queue of the samples declared once in `Queues`; samples 05 to 07 rewritten,
  08 to 10 new; `README.md` gains a quick start and a section on deployment.
- **Out of scope.** Any implementation.

## Stage 2: the thinnest path on PostgreSQL

Its contract is written out below, with the owner's decisions of 29 November 2026, and was
approved by the owner that day. Its public changes, `WorkClaimResult` and `WorkHeartbeatResult`
(S6) and sentences of documentation (S6, S7), are listed under
[Changes of the contract](#changes-of-the-contract).

### S5 · Coalescing enqueue, the wake and the schema, on PostgreSQL

**Track:** full · **Branch:** `epic-1/sprint-05-coalescing-enqueue` · **Implementer:** Opus
5.5, `xhigh` · **Needs:** S4B and the approval of Stage 2's contract.

- **Goal.** A coalescing item enqueued in the caller's transaction on PostgreSQL exists only
  if that transaction commits, and `WakeAsync` after the commit sets its queue's signal; the
  PostgreSQL store applies its schema where it is missing and checks the database.
- **Contract.** `PostgreSqlWorkStore.EnqueueAsync` for an unscoped coalescing queue, as
  `docs/storage.md`, W3 and W10 say; `WorkTransaction.WakeAsync`;
  `PostgreSqlWorkStore.ApplySchemaAsync` and `CheckDatabaseAsync`, so that the whole area
  `Schema` runs. `Join` hands `WorkTransaction` the client, as `WorkWorker` gets it, and W11
  is spelled once: an internal signal key that `WorkQueue` computes once, and one internal
  constant for the group. The store's check of the transaction's connection stays outside
  the async body of `EnqueueAsync`, so that it is thrown by the call, as S3's conformance
  case states. `docs/storage.md` says what PostgreSQL does with an enqueue on a transaction
  that has ended: Npgsql keeps its `Connection` after a commit or a rollback, so the refusal
  comes from the driver. From S4B: the enqueue's `delay`, counted from the database's now; the
  check of `Join`'s connection, which S5 holds on Npgsql, whose transaction objects are
  recycled.
- **Cases on one provider first** (X3): `ConformanceDatabase` gains `public abstract bool
  StoreImplemented { get; }`, true for PostgreSQL, and for SQL Server and MySQL from S14 and
  S15. A shared case
  that S5 to S12 un-skip begins with `Assert.SkipUnless(_database.StoreImplemented,
  SkipReason.NotImplemented)`; one that already runs on all three does not.
- **CI** (the architect's entry 5 after Stage 1): one step of the `build` job runs the samples
  after the tests, `dotnet run --project Moltaro.Work.Samples -c Release --no-build`. A sample
  that stops at a refusal says where and the program goes on, so it still exits 0.
- **Acceptance.** Conformance, area `Enqueue`: a second enqueue of a committed key reports
  `Coalesced` with the first's id, and after a rollback `Added`; two transactions that
  enqueue one key at once leave one item: at REPEATABLE READ the second either fails with
  the error its provider documents (W10) or waits and reports `Coalesced`. The queue's
  member is signalled by `WakeAsync` after the commit, once per queue; that case uses
  `LoopbackSignalHost` of TestSupport, where S4B moved it, and it also replaces the
  `LoopbackSignals` of `Moltaro.Work.Hosting.Tests`.
  Conformance, area `Schema`, which S4A wrote: where the schema is missing `ApplySchemaAsync`
  creates it, a second call changes nothing, another version is refused, and two calls at
  once both end with the schema in place. The samples `EnqueueInTransaction` and
  `EnqueueWithEfCore` (09) run to the end, in CI as well.
- **Out of scope.** Claims, logs, runs, scopes.

### S6 · Claim, lease, heartbeat and fenced completion

**Track:** full · **Branch:** `epic-1/sprint-06-claim-lease-fence` · **Implementer:** Opus
5.5, `xhigh` · **Needs:** S5.

- **Goal.** On PostgreSQL a coalescing item is claimed in a batch with a new fence, kept by
  heartbeats, claimed again by the next claim after its lease ended, with no rescuer
  process, and completed only by its current holder.
- **Contract.** `ClaimAsync` for an unscoped queue, `HeartbeatAsync`, and `CompleteAsync`
  for a coalescing item. In `Moltaro.Work`, in the contract commit, the change of Q3:

  ```csharp
  public readonly record struct WorkClaimResult(IReadOnlyList<WorkClaim> Claims, bool MoreClaimable);

  public readonly record struct WorkHeartbeatResult(IReadOnlyList<WorkClaim> Renewed, IReadOnlyList<WorkClaim> Refused);

  // IWorkStore, each instead of Task<IReadOnlyList<WorkClaim>>:
  Task<WorkClaimResult> ClaimAsync(WorkQueue queue, int count, TimeSpan lease, CancellationToken cancellationToken);
  Task<WorkHeartbeatResult> HeartbeatAsync(IReadOnlyList<WorkClaim> claims, TimeSpan lease, CancellationToken cancellationToken);
  ```

  - `WorkClaimResult` is documented as `WorkEnqueueResult` is: `Claims` holds at most the
    count asked for, empty when nothing was claimable; `MoreClaimable` says that the claim
    found a claimable item beyond those it took, one that a larger count would have taken,
    so it is never `true` with fewer claims than asked for, and another claim may take that
    item first; a `default` value has no list, which no claim returns.
  - Each provider knows it in the claim's own statement: the claim reads one candidate more
    than `count`, skipping locked rows, and takes `count` — PostgreSQL in the CTE of its
    `UPDATE … RETURNING`, SQL Server with `TOP` under `UPDLOCK, READPAST`, MySQL in the
    `SELECT … FOR UPDATE SKIP LOCKED` that begins its claim. No statement more: one row more
    is read and locked until the claim's transaction ends, and the worker that saw it hands
    the signal on.
  - `WorkHeartbeatResult` (review round 1): `Renewed` and `Refused` hold the objects of
    `claims` (the architect's entry 6 after Stage 1). The heartbeat skips locked rows, so that
    one delays no other claim; a claim in neither list has a row that another transaction
    locks, usually a caller's enqueue of its key, and the worker neither counts it renewed nor
    cancels its handler. PostgreSQL judges by the fence, in one statement, the rows it locks;
    a claim whose row is gone is refused, one whose row it could not lock is in neither.
  - Edits that state nothing new, in the same commit: the three stores' `ClaimAsync` and
    `HeartbeatAsync`, SQL Server's and MySQL's still refusing; the doubles
    `RecordingWorkStore` and `HandOutWorkStore`, the second reporting `MoreClaimable` while
    it has claims left; the conformance cases, which read `Claims`, `Renewed` and `Refused`.
    A case that expects an accepted heartbeat to return nothing now expects `Refused` empty
    and the claim in `Renewed`: a change of its assertion, which the coordinator agreed to on
    29 November 2026.
  - Sentences of documentation: the remarks of `IWorkStore` and `docs/storage.md` say what a
    claim and a heartbeat report.
- **Counting statements,** written once for S6, S7, S14 and S15 (the architect's entry 3
  after Stage 1). In TestSupport, folder `Conformance`, `public sealed class StatementCount`
  with `public int Value { get; }`, readable while the store runs, and `public void Add()`,
  called once for each command that the driver traces. A statement is a command or batch
  that the store executes; BEGIN and COMMIT, which each driver sends its own way, count on
  none, so the figures compare. In `ConformanceDatabase`,
  `public abstract IWorkStore CreateStore(StatementCount statements)`, a store as
  `CreateStore()` makes one, over a data source of its own whose commands, and no other
  store's, add to `statements`. `PostgreSqlDatabase` counts through the tracing that such a
  data source configures for itself (`NpgsqlDataSourceBuilder.ConfigureTracing`), in
  `ConfigureCommandFilter` and `ConfigureBatchFilter` both, with an `ActivityListener` on
  Npgsql's `ActivitySource`, without which the filters do not run, and disposes those data
  sources with the run. `SqlServerDatabase` and `MySqlDatabase` throw
  `NotSupportedException` until S14 and S15, which count through Microsoft.Data.SqlClient's
  `DiagnosticListener` and MySqlConnector's `ActivitySource`, telling the store's commands
  apart by a name of its data source, such as the application name of its connection string.
- **Acceptance.** Conformance, area `Claims`: a committed item is claimable (rule 1); many
  claimers at once never return one item twice and together return all; a claim returns
  at most `count`; an item due later by the database's clock, S4B's case of an enqueue with a
  delay, is claimed only once that clock is moved; an enqueue while waiting moves
  the due time earlier, unless the item waits for a retry (PQ8), and one while held makes
  the item run once more after its completion; an item whose holder died is claimed by
  another with the next attempt and a new fence, unless a heartbeat kept its lease; a
  holder whose item was claimed again has its heartbeat and its completion refused; a
  completion while an enqueue of the key is uncommitted waits for it, then makes the item
  waiting again with attempts from zero if it committed and deletes it if it rolled back,
  and is never refused with a current fence; a transaction that keeps one held item locked
  delays no heartbeat of the other claims, and its claim is neither renewed nor refused; a
  claim of two of three claimable items reports
  `MoreClaimable`, and one that takes the last claimable item, or leaves only an item due
  later or one that an open transaction keeps locked, does not. The statements per item of
  the claim and the completion of a batch, counted with `StatementCount`, are written to the
  test's output.
- **From S5.** A lease and a heartbeat are added as whole microseconds, as S5's enqueue adds
  its delay: Npgsql sends a `TimeSpan` of a day or more as an interval of days, which
  PostgreSQL adds as calendar days in the session's time zone.
- **Out of scope.** The worker loop, retries, scopes.
- **Made in its branch.** The breaker of `process.md` (the owner's rule of 29 November
  2026), which first worked beside S6's review.

### S7 · The worker and its hosting

**Track:** full · **Branch:** `epic-1/sprint-07-worker-and-hosting` · **Implementer:** Opus
5.5, `xhigh` · **Needs:** S6.

- **Goal.** The thinnest path end to end: a committed coalescing item is handled by a
  `WorkWorker` woken through Moltaro.Signals, without a host and in a generic host; due
  times wake it on the database's clock (W6); the idle bound limits a lost signal. It
  carries S8, the hosting package, which the owner merged into it on 29 November 2026. If
  one agent cannot carry it, it splits at the hosting, which then runs as S8 after it.
- **Contract, public.** `WorkWorker.RunAsync`; `AddWork` and `AddWorkWorker` as S4
  documents them, the refusal of a second worker of one queue included; `GetNextDueAsync`
  of PostgreSQL for an unscoped queue, S11 for a scoped one, with both of its durations,
  `UntilExpired` by the two retentions of S4B. Sentences of documentation, in the commit
  that carries what they describe: the remarks of `RunAsync` on handing on and on waiting
  say what W16 and W7 now say; for Q5, the summary of `AttemptEnded` ends "…until a raise in
  which a subscriber threw, or a wait for the signal that failed", the remarks of `Failed`
  gain "A wait for the signal that fails ends the raises in the same way: the raise before
  it is the last one.", and the sentence of `RunAsync` on a failed wait adds "and raises
  neither event during that stop"; the
  remarks name what is not implemented yet: the write of an attempt that did not complete
  (S9) and the deletes of expired items (S12). The `#pragma warning disable CS0067` of
  `WorkWorker.cs` goes, which ends exception X2.
- **Contract, internal: the decision component,** folder and namespace
  `Moltaro.Work.Policy`, which depends on nothing of the library; its tests are in
  `Moltaro.Work.Tests`, folder `Policy`.

  ```csharp
  namespace Moltaro.Work.Policy;

  internal enum WaitDeadlineEnum { Claimable = 1, IdleBound = 2, HandOn = 3 }
  internal readonly record struct WaitDeadline(DateTimeOffset At, WaitDeadlineEnum Kind);   // and what it is

  internal static class WaitPolicy      // rule 3, W6, W7, W16
  {
      // By the client's clock; lookedAt is the now of the last look, from which the idle bound counts, so that a round
      // that a heartbeat or an attempt's end ends does not move it, and claimableAt is lookedAt plus its UntilClaimable.
      // With a free lane: Claimable at claimableAt when it is at most idleBound after lookedAt, else IdleBound at
      // lookedAt plus idleBound; a reached claimableAt counts as none when afterEmptyClaim, the look after a claim that
      // took nothing at once after a look that returned zero (W7). Without one: HandOn at claimableAt (W16), or null.
      public static WaitDeadline? GetDeadline(
          DateTimeOffset lookedAt, DateTimeOffset? claimableAt, TimeSpan idleBound, bool laneFree, bool afterEmptyClaim);
  }

  internal static class LeasePolicy     // rule 6
  {
      // Lost once leaseDuration has passed, by the client's clock, since the last claim or heartbeat that renewed the
      // lease was sent: the database counted the lease from its own now after that instant.
      public static bool IsLost(DateTimeOffset now, DateTimeOffset renewalSentAt, TimeSpan leaseDuration);
  }
  ```

  The attempt's timeout is no decision of the policy, whose decisions principle 8 names: it
  is one duration from the start of the handler, which a `CancellationTokenSource` of the
  client's clock keeps exactly; what a failure after it records is decided with the outcomes
  in S9.
- **Contract, internal: the worker's loop,** in the root folder, because it uses the root's
  types and the root uses it (principle 12). `WorkWorker` keeps the public surface, the
  events and the passes of `RunAsync`; its validated options, client and handler become
  internal get-only properties for the two types below. Their private members are the
  implementer's.

  ```csharp
  namespace Moltaro.Work;

  // The attempts on a worker's lanes and their leases. The loop is its one owner (S7R): every member runs on the
  // loop or is awaited by it, and nothing else changes its state.
  internal sealed class WorkLanes
  {
      public WorkLanes(WorkWorker worker, CancellationToken stoppingToken);
      public int Free { get; }                                          // the lanes that run no attempt
      public DateTimeOffset? NextHeartbeatAt { get; }                   // null while no attempt runs
      public void Start(WorkClaim claim, DateTimeOffset claimSentAt);   // claimSentAt by the client's clock
      public Task? Ended { get; }                                       // completes once an attempt has ended
      // Once Ended completed: takes the ended attempt out, its lane free again, and returns its completed RunAsync.
      public Task<WorkAttemptEndedEventArgs?> TakeEnded();
      // One HeartbeatAsync for the attempts still renewed: it leaves out each lease that LeasePolicy counts as lost,
      // whose own lease timer cancels its handler, and cancels the handler of each that the fence refused; one neither
      // renewed nor refused keeps its last renewal. It ends at the earliest end of a lease it renews, and the next one
      // then goes at once, without that lease. The store's exception propagates.
      public Task HeartbeatAsync(CancellationToken cancellationToken);
  }

  // One claim on a lane: the handler with a token of its own, which the stop, the attempt's timeout and a lost lease
  // cancel, then the outcome written with the claim's fence. A lease timer of its own, on the client's clock, cancels
  // the token at the lease's end, whatever the loop is doing.
  internal sealed class WorkAttempt
  {
      public WorkAttempt(WorkWorker worker, WorkClaim claim, DateTimeOffset claimSentAt, CancellationToken stoppingToken);
      public WorkClaim Claim { get; }
      public DateTimeOffset RenewalSentAt { get; }   // when the last renewal of the lease was sent, by the client's clock
      public bool Renewing { get; }                  // until the timeout came or the lease was lost
      public void Renewed(DateTimeOffset sentAt);
      public void LoseLease();                       // cancels the handler's token; the lease is renewed no more
      // The arguments of AttemptEnded once the write was done or refused; null when nothing is written; faulted with
      // the store's exception when the write failed.
      public Task<WorkAttemptEndedEventArgs?> RunAsync();
  }
  ```
- **The passes,** as W6, W7 and W16 decide them. At `Joined`, `Signaled` or a `Claimable`
  deadline the worker claims for its free lanes; at an `IdleBound` deadline it looks; at a
  `HandOn` deadline it sets the queue's key, once for that time. After a claim that filled
  its free lanes it hands the signal on when the claim reported `MoreClaimable`, and does not
  look; after one that took fewer it looks. After a look it waits until the deadline of
  `WaitPolicy`, which a look that found something claimable has already reached. When an
  attempt's end frees a lane, it claims if its last claim reported `MoreClaimable`, and
  otherwise looks. While no lane is free it does not wait for its signal, only for an
  attempt's end, a `HandOn` deadline and the stop. It sends a heartbeat every
  `HeartbeatInterval` while an attempt runs, the stop included; one that fails raises
  `Failed` and is tried again after the shorter of `FailureDelay` and `HeartbeatInterval`, so
  that the try comes before the end of a lease it renews. No lock is held across the await of a
  handler.
- **Events.** `Failed` and `AttemptEnded` are raised on the worker's loop only, one at a time,
  each by a loop over its invocation list (`Delegate.EnumerateInvocationList`), with the rules
  of their documentation. Q5: a wait for the signal that fails ends the raises as a subscriber
  that threw does, so `RunAsync` ends with the exception of whichever came first, alone.
- **Until a later sprint.** An attempt that ends with anything but `Completed` writes nothing
  and leaves its item to its lease, until S9 decides its outcome and writes it. The worker
  leaves `UntilExpired` out of `WaitPolicy` and calls no `DeleteExpiredAsync`, which
  PostgreSQL refuses until S12, which adds both.
- **Hosting,** from S8: the log lines of the remarks of `WorkServiceCollectionExtensions`,
  written from `AttemptEnded` and `Failed` (S4B). The hosting tests keep their store double
  `HandOutWorkStore`, which needs no database, and the `windows` job keeps their step. The
  record of how each wait ended, which S7 wrote and nothing read, went in S7R; S12 records it
  with the counter that reads it.
- **To read.** `ISignalSubscription.WaitAsync` of Moltaro.Signals 0.1.0: a member is busy from
  a return to its next wait, and a set meanwhile stays pending unless another member waits.
- **Acceptance.**
  - Policy tests of `WaitPolicy` and `LeasePolicy` at their edges.
  - `Moltaro.Work.Tests`, area `Workers`, over doubles of the store and the signals and a
    `FakeTimeProvider`: a handler's token is cancelled once its lease counts as lost while
    its heartbeats fail or neither renew nor refuse it; a wait for the signal that fails,
    followed by a write that fails during the stop, ends `RunAsync` with the wait's exception
    and raises no `Failed` (Q5).
  - Conformance, area `Worker`, with an in-process `SignalHost` and one `FakeTimeProvider`
    for host and client, which `LoopbackSignalHost` takes as a parameter, and the worker's
    statements counted by `StatementCount`, to which S7 adds `Task WaitForAsync(int value,
    CancellationToken cancellationToken)`, complete once `Value` has reached `value`. A
    commit and its `WakeAsync` start the handler without moving a clock; an item due in 30
    seconds starts once both clocks moved; an idle worker sends no statement before its idle
    bound and one then; two workers of one lane each share a commit of three items without
    waiting for an idle bound, and a due time reached while one worker's lanes are busy wakes
    the other (W16); a completion that applies a mark starts the item again without a
    signal; an item that falls due after the worker's look, but that another store claims
    first, keeps no later item from starting at its own due time (Q2); a due item locked by
    an open transaction costs no statement until that transaction ends or the idle bound
    (W7); with three lanes at most three handlers run at once; a
    handler that outlives the lease keeps its item; one whose item was claimed again, by
    another worker or on another lane of its own, has its token cancelled and its completion
    refused; at its `AttemptTimeout` an attempt's token is cancelled and its lease is renewed
    no more; a stop cancels the handlers and `RunAsync` completes after they ended; a wrong
    schema version, or a database not in UTF8, ends `RunAsync` with
    `InvalidOperationException`; an unreachable database raises `Failed` and the worker goes
    on after `FailureDelay`; of two subscribers to `Failed`, the second is called when the
    first throws, `Failed` is not raised again, and `RunAsync` then ends with the first one's
    exception, after the stop; a failing `WaitAsync` ends `RunAsync` with its exception;
    S4B's cases, `AttemptEnded` with `Completed` and with `Refused`. The statements per item
    of one worker of one lane, and of two workers that share a burst, are written to the
    test's output (Q3).
  - Hosting: S4's tests of `Registration` pass, and those S4B changed and added, the log
    lines read through a logger provider of the test, except three that need S9's writes and
    pass there: the Error of a dead item, and the Warning of a retried attempt whose handler
    threw or ran longer than its timeout.
  - The samples `WorkerWithoutHost` (03), `GenericHostWorker` (04), `TwoProcesses` (08) and
    `RecurringWork` (10) run to the end.
- **Out of scope.** Retries, giving up, releases and requeue (S9); scopes (S11); retention
  and metrics (S12); options bound from configuration; health checks.

### S7R · The architect's list after Stage 2

**Track:** refactoring · **Branch:** `epic-1/sprint-07r-loop-and-store` · **Refactorer:** Opus
5.5, `high` · **Needs:** S7.

- **The review.** The architect read the whole code base on 30 November 2026 and returned six
  entries and two questions. The coordinator took entries 1 to 5 into S7R; entry 6, the documents
  against the code, was the planner's, with Stage 3's contract. Question A, the lease as a token
  source, and question B, the longest durations, change behavior, so they are joined to S9, and B
  also to S14. The notes for later sprints are in the briefs of S9, S12, S14 and S15.
- **Entries**, each its own commit, with no change of behavior, public member or assertion; KISS
  holds as everywhere: 1. the loop is the one owner of `WorkLanes`, and takes an ended attempt out
  itself; 2. one `InOwnTransactionAsync<T>` in `PostgreSqlWorkStore`, for every operation but
  `ApplySchemaAsync`; 3. the test doubles lose their duplicate switches and handlers; 4.
  `WorkWorker._waitEndedAt`, written in six places and read in none, goes; 5. `RunPassesAsync`
  loses a redundant wait for the stop, and W7's rule moves out of four variables.
- **Acceptance.** Build, format and every test green after each commit; the statements per item
  of S6 and S7, the idle statement count and the loaded run of S7's `Workers` tests unchanged.

## Stage 3: hardening and widening on PostgreSQL

Its contract is written out below and was approved by the owner on 30 November 2026. Its
public changes are listed under [Changes of the contract](#changes-of-the-contract); every
other type and member is internal.

### S9 · Retries, dead items, release and requeue; logs and runs

**Track:** full · **Branch:** `epic-1/sprint-09-retries-logs-runs` · **Implementer:** Opus
5.5, `xhigh` · **Needs:** S7R and the approval of Stage 3's contract.

- **Goal.** A failed or retried attempt is due again after its backoff; after the attempt
  limit the item is dead with its reason; a requeue puts it back; a stop releases what runs.
  Log and run queues on PostgreSQL: payloads, keys while active (W2), log items deleted
  after success (PQ2), runs kept with their outcome. It carries S10, which the owner merged
  into it on 29 November 2026. If one agent cannot carry it, it splits at the shapes: logs and
  runs run as S10 after it — their enqueue, completion and the release of the key, requeue's
  `KeyActive`, area `Shapes` and sample 06.
- **Contract, public.** No new member. The writes, requeue, and the enqueue and completion of
  log and run items work on PostgreSQL. `WorkClient.RequeueAsync` loses its "Not implemented
  yet." and its `NotSupportedException`, `RunAsync` and `IWorkHandler` their sentences on these
  writes. The sentences of [Changes of the contract](#changes-of-the-contract) come with what
  they describe.
- **Contract, internal: the decision of an attempt,** in `Moltaro.Work.Policy`, tested in
  folder `Policy`.

  ```csharp
  namespace Moltaro.Work.Policy;

  // How the handler ended, a failure as Retry: not WorkHandlerResultEnum, as Policy uses nothing of the library.
  internal enum AttemptEndEnum { Completed = 1, Retry = 2, GiveUp = 3 }
  internal enum AttemptWriteEnum { Complete = 1, Retry = 2, GiveUp = 3, Release = 4 }   // what the worker writes

  internal static class AttemptPolicy   // rules 6 and 7, W9, W13
  {
      // After a claim: an attempt beyond the limit is given up without its handler, because the lease of the attempt
      // before it ended without an outcome.
      public static bool IsBeyondLimit(int attempt, int attemptLimit);

      // After the handler: Complete for Completed, also after the timeout or the stop; Release for anything else once
      // the stop began (W9); GiveUp for GiveUp, and for Retry at the limit; Retry otherwise.
      public static AttemptWriteEnum GetWrite(AttemptEndEnum end, int attempt, int attemptLimit, bool stopping);

      // The delay of a retry of attempt n: retryDelay doubled n − 1 times, at most maxRetryDelay, without overflow.
      public static TimeSpan GetRetryDelay(int attempt, TimeSpan retryDelay, TimeSpan maxRetryDelay);
  }

  internal static class LeasePolicy     // rule 6; GetLeaseEnd replaces IsLost
  {
      // The end of a lease by the client's clock: leaseDuration after the claim or heartbeat that last renewed it was
      // sent, because the database counted the lease from its own now after that instant. It is lost from then on.
      public static DateTimeOffset GetLeaseEnd(DateTimeOffset renewalSentAt, TimeSpan leaseDuration);
  }
  ```

  The three tests of `LeasePolicyTests` become one: a lease ends its duration after its renewal
  was sent. Their edge, lost at the end itself, moves to where the end is compared: the lease's
  token source, which `LostLeaseTests` hold, and the heartbeat's "reached" check. The
  coordinator approved the change with this contract.
- **Contract, internal: the attempt,** with question A.

  ```csharp
  // Its members but RunAsync run on the worker's loop; RunAsync runs on the thread pool.
  internal sealed class WorkAttempt : IDisposable
  {
      public WorkAttempt(WorkWorker worker, WorkClaim claim, DateTimeOffset claimSentAt, CancellationToken stoppingToken);
      public WorkClaim Claim { get; }
      public DateTimeOffset RenewalSentAt { get; }
      public bool Renewing { get; }                  // until the timeout came or the lease ended or was lost
      public void Renewed(DateTimeOffset sentAt);    // moves the lease's end to LeasePolicy.GetLeaseEnd(sentAt, …)
      public void LoseLease();                       // ends the lease at once
      // The arguments of AttemptEnded once the write was done or refused, faulted with the store's exception when the
      // write failed; every attempt writes once.
      public Task<WorkAttemptEndedEventArgs> RunAsync();
      public void Dispose();                         // its token sources, when WorkLanes takes the attempt out
  }
  ```

  - **The lease** is a `CancellationTokenSource` on the client's clock, as the timeout already
    is, due at `TimerDelay.Until(LeasePolicy.GetLeaseEnd(…), now)`: `Renewed` moves it with
    `CancelAfter`, `LoseLease` cancels it with `CancelAsync`, off the loop, and the handler's
    token links the stop, the timeout and the lease. The `ITimer`, its callback and the lock go.
    The loop owns the sources: `WorkLanes` disposes an attempt when it takes it out, so that no
    renewal meets a disposed source, and `RunAsync` disposes nothing. `WorkLanes.HeartbeatAsync`
    leaves out a lease whose `GetLeaseEnd` is reached, and ends at the earliest end it renews.
  - **`RunAsync`.** At its top, a claim that `IsBeyondLimit` is given up without the handler,
    with the reason "Attempt {n} is beyond the attempt limit of {limit}: the lease of the attempt
    before it ended without an outcome." and no exception. Otherwise it runs the handler and keeps
    what it throws, which `HandleAsync` turns into `null` today. A `null` result is the failure
    `InvalidOperationException("The handler returned no result.")`; a failure once the timeout's
    token is cancelled becomes `TimeoutException("The attempt ran longer than its AttemptTimeout
    of {AttemptTimeout}.")`, with that failure as its inner exception. `GetWrite` decides the
    write, which takes `CancellationToken.None` (W9), and a retry takes `GetRetryDelay`.
  - **Reasons.** A retry or a give-up writes the handler's reason; for a failure, the
    exception's `ToString()`; for a `Retry()` without one, "The handler asked for a retry.".
    `WorkChecks.CutReason(string reason)` replaces U+0000 and each unpaired surrogate with
    U+FFFD, so that every provider stores it, and keeps at most 4000 characters, 3999 when the
    4000th is a high surrogate. `AttemptEnded` reports the reason written with `Retried` and
    `Dead`, and the exception whenever the handler failed. The remarks of `IWorkHandler` on the
    reason of a failed attempt, W13 and the limits of `docs/storage.md` say that U+0000 and
    unpaired surrogates are replaced.
- **The loop.** When it reports `Retried`, the claimable time it knows becomes the earlier of
  itself and its now plus `GetRetryDelay` of that attempt, so that its next deadline is at most
  the retry's delay also when the freed lane claimed without a look (W16). When it reports
  `Released`, it sets the queue's key with `CancellationToken.None`, because the stop has
  cancelled its own token (W16). `RunAsync` no longer returns `null`, so `TakeEnded` of
  `WorkLanes` returns `Task<WorkAttemptEndedEventArgs>`.
- **On PostgreSQL,** one statement each, in `InOwnTransactionAsync` (S7R) at READ COMMITTED but
  for the enqueue (W10); `docs/storage.md` and `IWorkStore` say what each does. Beyond them:
  - a fenced write waits for a transaction that locks its row and decides by the row as it left
    it, as `CompleteAsync` does, so the current fence is never refused; a scope stays refused
    until S11;
  - a log or run enqueue waits for an uncommitted enqueue of its key, and one that reports
    `KeyActive` locks the active row until the caller commits, as a coalescing enqueue does, so
    the holder's heartbeats skip it meanwhile. S9 adds to `docs/storage.md`'s "Nothing" that the
    active row stays locked until the caller commits;
  - a requeue reports `KeyActive` also against an enqueue that commits while it waits, never the
    unique violation, and commits without its token, so that a requeue that committed completes
    with its result: `InOwnTransactionAsync` gains `bool commitWithoutToken`, without a default,
    before its `CancellationToken`, `true` only for the requeue. `WorkClient.RequeueAsync` then
    sets the key with `CancellationToken.None`.
- **Acceptance.**
  - Policy: each member of `AttemptPolicy` at its edges, `GetRetryDelay` at attempt 1000 with
    delays of 3650 days included.
  - `Moltaro.Work.Tests`, area `Workers`, over doubles: a reason of 4001 characters is written
    cut to 4000, one whose 4000th character begins a surrogate pair to 3999; a `null` result, a
    `Retry()` without a reason and an exception text with U+0000 write their sentences;
    `LostLeaseTests` pass unchanged.
  - Conformance, area `Retries`: a failing handler's item is due again after the backoff by the
    database's clock, with the next attempt, and starts then without a signal (W16); a retried
    item whose worker's one lane another item keeps busy wakes another member at its due time,
    once (W16); after `AttemptLimit` failures it is dead with the exception's text; a lease lost
    on the last attempt makes it dead at the next claim, and the handler does not run; a stop
    releases a running item as PQ7 says and wakes another worker (W16); a requeue makes a dead
    item waiting with attempts from zero, and of another item reports `NotDead`; a new store and
    worker continue the attempts (rule 8); a retry, give-up or release with a reclaimed fence is
    refused, and with the current fence waits for an uncommitted enqueue of the key and is never
    refused; a dead coalescing item, and one that ends dead after an enqueue while held, behave
    as PQ1 says; question B: an enqueue's and a retry's delay of 3650 days, a claim's lease of two
    days and a dead retention of 3650 days each end at their whole duration by the database's
    clock; the cases of S4B in this area: `AttemptEnded` with `Retried`, `Dead`
    and `Released`, a handler that gives up makes its item dead at once with its reason, a throw
    after the attempt's timeout is retried as a timeout, and a handler that ignores its token
    after its attempt timeout loses the item to the next claim.
  - Conformance, area `Shapes`: a log item's payload reaches its handler; two enqueues without a
    key are two items; with an active item's key the second is `KeyActive` with its id, S4B's case
    of area `Enqueue`, and once the first completed a new one is `Added`; a log item is deleted
    after success; a run is kept finished with its attempts and times; a dead run gives up its
    key; a requeue of a dead run reports `KeyActive` when an active item has its key, also one
    whose enqueue is uncommitted while the requeue runs and then commits, and `Requeued` when that
    enqueue rolls back.
  - The three log-line tests of `Registration` that S7 leaves to S9 pass. The samples
    `RetriesAndRequeue`, over a coalescing queue and waiting for `AttemptEnded`, which shows
    `GiveUp`, and `LogsAndRuns` run to the end; `docs/storage.md` says how an application reads
    its runs (PQ4), and its sentence that the worker is to cut a reason becomes true.
- **Breaker's targets, in order.**
  1. The fence of the new writes and of the log and run completion: a reclaimed fence changes
     nothing; the current fence waits for a lock and is never refused; a mark survives a retry
     and a release and revives a give-up.
  2. Requeue: never the unique violation; `KeyActive` or `Requeued` against an enqueue of the key
     at the same moment; `NotDead` for every item that is not a dead item of that queue; the
     signal set only after the commit.
  3. The keys of logs and runs: never two active items of one key, under concurrent enqueues and
     requeues; a key free again once its item finished or died.
  4. Attempts: counted at each claim and given back only by a release; the lease lost on the last
     attempt makes the item dead without its handler; a new store continues them (rule 8).
  5. Question A: a handler's token cancelled at the lease's end without a lock, never by a
     disposed source; no exception when a renewal meets an attempt that just ended; no lease
     timer left once the attempt was reported.
  6. Question B's durations, and the cut of a reason.
- **From S5.** A retry delay is added as whole microseconds, as S5's enqueue adds its delay:
  Npgsql sends a `TimeSpan` of a day or more as an interval of days, which PostgreSQL adds
  as calendar days in the session's time zone.
- **From S6.** The half of S6's acceptance on an enqueue while the item waits for a retry
  (PQ8) runs here: its case in area `Retries` needs `RetryAsync`.
- **Out of scope.** Scopes, retention.

### S11 · Scopes

**Track:** full · **Branch:** `epic-1/sprint-11-scopes` · **Implementer:** Opus 5.5,
`xhigh` · **Needs:** S9.

- **Goal.** In a scoped queue on PostgreSQL no item is claimed while another of its scope
  is held, kept by the plain table `moltaro_work_scope` and its primary key, without
  advisory locks (rule 10, D9).
- **Contract, public.** `EnqueueAsync` with a scope, `ClaimAsync` and `GetNextDueAsync` for a
  scoped queue, and the fenced writes that end a hold; a scoped claim reports `MoreClaimable`
  as S6 defines it. From Q2: the `UntilClaimable` of a scoped queue leaves out the waiting
  items whose scope is held (W7); `WorkNextDue.UntilClaimable`, `IWorkStore.GetNextDueAsync`
  and `docs/storage.md` say so, as [Changes of the contract](#changes-of-the-contract) lists
  it. Nothing changes in the core.
- **Contract, internal: the scope rows,** in `PostgreSqlWorkStore`, whose own operations run in
  `InOwnTransactionAsync` (S7R).
  - A row of `moltaro_work_scope` exists exactly while an item of its scope is held, and names
    that item. A claim that takes a waiting item with a scope inserts its row in the claim's
    transaction, in its one statement where it can; a held item whose lease ended is claimed
    again with the row that names it, and no other item of its scope. Each fenced write that
    ends a hold — `CompleteAsync`, with a mark applied or not, `RetryAsync`, `GiveUpAsync`, with
    a revival or not, and `ReleaseAsync` — deletes the row in its own statement, after it locked
    its item, where the fence held; a refused write leaves it. S9's refusal of a scope goes.
  - A scoped claim takes, of the claimable items in S6's order, at most one per scope and none
    whose scope has a row; items without a scope are not serialized. It leaves out held and
    repeated scopes before it counts, so that the waiting items of a held scope never fill a
    batch. Claims insert their scope rows in the order of the scope, so that two claims never
    wait for each other's rows in a cycle; of two claims racing for one free scope, the item
    whose row the other inserted is left out, never a unique violation. `MoreClaimable` counts
    only an item a larger count would have taken, so it is false when the claim took fewer.
  - `EnqueueAsync` stores the scope with the item it adds, for every shape; a coalescing item
    keeps the scope of the enqueue that added it (W3).
  - `GetNextDueAsync`: `UntilClaimable` as for an unscoped queue, over the waiting items whose
    scope has no row.
- **Acceptance.** Conformance, area `Scopes`: two items of one scope are never held at once,
  also under many concurrent claimers over many scopes, which never fail with a deadlock; a
  batch takes at most one item per scope, and items of several scopes together; a held scope
  keeps no item of another scope from being claimed, even when more of its own waiting items
  than a batch holds are due earlier; an item of another scope that falls due while a held
  scope's item waits starts at its due time (Q2); after a completion the next item of the
  scope starts without waiting for an idle bound (W16); when a held item's lease ends, that
  item and no other of its scope is claimed; an item waiting behind a held scope costs no
  statement; items without a scope are not serialized; no scope row remains once nothing is
  held, after each of the four writes, a completion that applies a mark and a revival
  included; an item waiting for a retry lets the next item of its scope be claimed first; a
  claim that leaves only items of held scopes, or of a scope it took, reports no
  `MoreClaimable`, and one that leaves an item of a free scope does. The sample `ScopedItems`
  runs to the end.
- **Breaker's targets, in order.**
  1. Two items of one scope never held at once: concurrent claimers over many scopes, a reclaim
     after a lease ended, a completion that applies a mark, a revival; and no claim fails with a
     deadlock.
  2. A scope row exactly while its item is held: inserted by the claim that takes it, deleted by
     each write that ends the hold and by no refused one, none left once nothing is held.
  3. `UntilClaimable` and `MoreClaimable` exact under held scopes, and no statement while an
     item waits behind a held scope (W7, Q2).
- **Out of scope.** Any order beyond the due time.

### S12 · Retention and metrics

**Track:** full · **Branch:** `epic-1/sprint-12-retention-metrics` · **Implementer:** Opus
5.5, `xhigh` · **Needs:** S11.

- **Goal.** Dead items and finished runs are deleted after their retentions, in bounded
  batches, by the worker, at the expiry the database tells it, without a signal. Each worker
  reports concept §9's metrics through `System.Diagnostics.Metrics`, adding no statement. It
  carries S13, which the owner merged into it on 29 November 2026.
- **Contract, public.** `DeleteExpiredAsync` of PostgreSQL, with `FinishedRetention` for
  finished runs and `DeadRetention` for dead items (S4B), over the index `(queue, state,
  finished_at)`: one statement in `InOwnTransactionAsync`, at most its count, oldest
  `finished_at` first, skipping locked rows and judging each row it locked by its state and
  `finished_at`. In `Moltaro.Work`, as [Changes of the contract](#changes-of-the-contract)
  lists them:

  ```csharp
  // The meter of the workers. Its remarks name each instrument of the table below.
  public static class WorkMetrics
  {
      public const string MeterName = "Moltaro.Work";
  }

  // Two values more, which the gauges report; IWorkStore.GetNextDueAsync and docs/storage.md say what they are.
  public readonly record struct WorkNextDue(TimeSpan? UntilClaimable, TimeSpan? UntilExpired, long Depth, TimeSpan? OldestDueAge);
  ```

  - `Depth` is the number of the queue's waiting items, due or not; `OldestDueAge` the time
    since the due time of its earliest waiting item that is due, by the database's clock, and
    `null` when none is due. PostgreSQL computes both in the look's statement, `Depth` from the
    waiting index. The stores of SQL Server and MySQL, still refusing, and the doubles take the
    new form, as edits that state nothing new.
  - The instruments are created once, on one static meter of that name, and each measurement
    is tagged `moltaro.work.queue` with the queue's name and taken on the worker's loop:

    | Name | Instrument | Unit | Taken |
    | --- | --- | --- | --- |
    | `moltaro.work.claims` | `Counter<long>` | `{item}` | The items of each claim that took any |
    | `moltaro.work.completions` | `Counter<long>` | `{item}` | Each attempt reported `Completed` |
    | `moltaro.work.retries` | `Counter<long>` | `{item}` | Each attempt reported `Retried` |
    | `moltaro.work.dead` | `Counter<long>` | `{item}` | Each attempt reported `Dead` |
    | `moltaro.work.idle_claims` | `Counter<long>` | `{item}` | The items of a claim at once after a look at an `IdleBound` deadline that returned zero |
    | `moltaro.work.depth` | `Gauge<long>` | `{item}` | `Depth`, at each look |
    | `moltaro.work.oldest_due_age` | `Gauge<double>` | `s` | `OldestDueAge` in seconds, 0 for `null`, at each look |

  - A rising `idle_claims` says that wakes are missing or late, or the signal host out of
    reach; it also counts items whose holder died and rows that W7 waits out. It replaces the
    Warning that S8 was to design (the coordinator, 29 November 2026).
  - The summary of `WorkWorker.Failed` names a failed delete, and `RunAsync`'s "Not implemented
    yet" on deletes goes.
- **Contract, internal: the wait.**

  ```csharp
  internal enum WaitDeadlineEnum { Claimable = 1, IdleBound = 2, HandOn = 3, Expired = 4 }   // Expired: it deletes

  internal static class WaitPolicy
  {
      // As S7's, with expiredAt, lookedAt plus the look's UntilExpired; a delete is due at expiredAt, or at
      // deleteNotBefore when that is later, an idle bound after the look that followed a delete that took fewer than its
      // batch (W7). With a free lane: the earlier of Claimable at claimableAt and Expired, Claimable at a tie, when
      // the Claimable is at most idleBound after lookedAt and the Expired less, else IdleBound at lookedAt plus
      // idleBound. Without one: the earlier of HandOn at claimableAt and Expired, HandOn at a tie, or null. A reached
      // claimableAt counts as none with a free lane when afterEmptyClaim.
      public static WaitDeadline? GetDeadline(
          DateTimeOffset lookedAt, DateTimeOffset? claimableAt, DateTimeOffset? expiredAt, TimeSpan idleBound,
          bool laneFree, bool afterEmptyClaim, DateTimeOffset? deleteNotBefore);
  }
  ```

- **The passes.**
  - **The signal and the deadline apart.** The loop waits for its signal, until the deadline,
    exactly while a lane is free (W16), and otherwise for a timer to the deadline, whatever its
    kind. S7 tells the two apart by `HandOn`, which `Expired` without a free lane breaks.
  - **The delete pass.** At an `Expired` deadline the worker deletes up to
    `RetentionBatchSize`, then looks. After a full batch the next comes at that look's `Expired`
    deadline, after a due claim at a tie, so attempt ends, heartbeats and the claims of what each
    look finds come between batches; a signal set during a pass stays pending until it has ended.
    After a batch that took fewer, the next delete comes no sooner than an idle bound after that
    look (W7, the coordinator's decision after review round 1). It needs no free lane and costs one
    look per batch; a failed delete is a failed pass (W12). During a pass, a due row that a
    transaction keeps locked costs a claim and a look per batch, or a hand-on per batch while no
    lane is free (W7, W16).
  - **A look at a backlog,** as W16 says (Q10).
  - **How a wait ended** is recorded where the `IdleBound` deadline is reached and read by the
    claim that follows its look, with `idle_claims` and its test, in the fewest places that hold
    the rule: S7R removed the record that S7 wrote in six places and nothing read.
- **Acceptance.** Conformance, area `Retention`: a dead item and a finished run are deleted
  after their retention by the database's clock, and not before; a delete removes at most
  its batch, oldest first; a waiting or held item is never deleted, and a delete neither
  waits for nor removes an item that a requeue or a reviving enqueue holds locked, which
  costs one delete and one look per idle bound and no statement between them, with or without a
  free lane (W7); a worker deletes at the expiry without a signal, also while
  every lane is busy, and one whose claims keep its lanes full at most an idle bound late; an
  item that falls due during a delete of many batches starts at its due time, and heartbeats go
  on during the pass; S4B's case: a finished run and a dead item are each deleted after their
  own retention. Area `Claims`: `Depth` and `OldestDueAge` over waiting items due and not due,
  and the time of a look over 100 000 waiting items written to the output, as S6 writes its
  statements. Policy: the wait with an expiry, with and without a free lane, at a tie, and
  after a delete that took fewer than its batch. A `MeterListener` in area `Worker` sees each
  instrument with its tag after the event it counts, `moltaro.work.idle_claims` after a claim
  at the idle bound and not after one at a signal, and the gauges after a look; the idle
  statement count of S7 is unchanged. "Deployment" of `README.md` says that `idle_claims`
  exists.
- **Using the metrics** (the owner's question of 30 November 2026). The instruments are
  `System.Diagnostics.Metrics` of .NET, which OpenTelemetry collects with
  `AddMeter(WorkMetrics.MeterName)`; the core takes no dependency for it. `README.md` gains a
  section "Metrics" with that wiring and the names a Prometheus exporter gives them, such as
  `moltaro_work_claims_total` and `moltaro_work_oldest_due_age_seconds`. A sample `11-Metrics`
  collects them with OpenTelemetry's in-memory exporter, which only the samples reference,
  and prints them; it runs to the end.
- **Breaker's targets, in order.**
  1. Retention never deletes an item that is not finished or dead, nor before its state's
     retention by the database's clock, also against a requeue, a reviving enqueue and a
     give-up's revival, and never waits for a locked row.
  2. Bounded batches with a look between them, oldest first, each state under its retention.
  3. No statement while nothing is due, outside a delete pass: deletes at expiry without a
     signal, the idle statement count, a delete behind a lock that costs one delete and one look per
     idle bound (W7); deletes under a backlog at most an idle bound late; the hand-on once per due
     time while every lane is busy, unchanged.
  4. The metrics: each event counted once, with its tag, and `idle_claims` only at the idle
     bound.
- **Out of scope.** A retention of waiting or held items, which are never deleted; tracing;
  log lines beyond S4's.

### S12R · The architect's list after Stage 3

**Track:** refactoring · **Branch:** `epic-1/sprint-12r-wait-state` · **Refactorer:** Opus 5.5,
`xhigh`, raised by the coordinator because entry 1 is in the zone of the decision component ·
**Needs:** S12.

- **The review** of 30 November 2026: the coordinator took five entries, and the owner's answer to
  question A (Q11) a sixth; point 2a and questions B and C went to the contract of Stage 4, the other
  notes to S14 to S18; the coordinator refused question D, a hand-on at every stop, by principle 5.
- **Entries**, each its own commit, with no change of behavior, public member or assertion; KISS
  holds as everywhere: 1. the worker's wait is one internal `WaitState` in `Moltaro.Work.Policy`,
  whose pure transitions and `GetDeadline(idleBound, laneFree)` replace `WaitPolicy.GetDeadline`;
  2. `PostgreSqlWorkStore` checks cancellation once, after a shared case that every operation called
  with a cancelled token ends cancelled and sends no statement; 3. `ScopeRaceTests` moves into
  `ScopesConformance`; 4. `RunAsync`'s remarks cite no label of this plan; 5. the helpers of the
  conformance suite live once; 6. `RunAsync`'s remarks state the guarantees only (Q11).
- **Acceptance.** Every check green after each commit; every statement figure and exact count of
  S6 to S12, and S7's loaded run, unchanged.

## Stage 4: the other providers

Its contract is written out below, with what the open questions and the architect's review of Stage
3 raised; its public changes are listed under [Changes of the contract](#changes-of-the-contract),
and every other type and member is internal or test code. The conformance suite gains the shared
cases that these briefs name, which PostgreSQL's store passes as well. Each provider runs every
shared case, the scope race among them, which S12R moved from `ScopeRaceTests` into
`ScopesConformance`. A case that only one database needs lives in the test project of its provider.

### S14 · The SQL Server provider

**Track:** full · **Branch:** `epic-1/sprint-14-sqlserver` · **Implementer:** Opus 5.5,
`xhigh` · **Needs:** S12R and the approval of Stage 4's contract.

- **Goal.** `SqlServerWorkStore` implements every operation with the SQL of SQL Server, and the
  whole conformance suite passes on SQL Server 2019 in CI.
- **Contract, public.** Every member of `SqlServerWorkStore`, with the facts of S3's brief: claims
  that skip locked rows under READ_COMMITTED_SNAPSHOT, the enqueue of W10 and the cancellation of Q4;
  `ApplySchemaAsync` in one transaction, all or nothing, as S4A documents it. Its remarks lose "Not
  implemented yet". In the contract commit, the change of the version-1 script that [Changes of the
  contract](#changes-of-the-contract) lists, `IGNORE_DUP_KEY = ON` on `moltaro_work_scope_pk`, with
  one sentence of why in the "SQL Server" section of `docs/storage.md`.
- **One batch per operation** (question B of the architect's review of Stage 3), as "Statements" of
  `docs/storage.md` says. `OUTPUT … INTO` a table variable carries what a write changed to the
  statements after it in the batch: the claims and `MoreClaimable`, or the item whose hold a fenced
  write ended, whose scope row it deletes.
- **Reads that decide a write.** Under READ_COMMITTED_SNAPSHOT a plain read sees the statement's
  snapshot, neither an uncommitted change nor a lock. A claim reads its candidates `WITH (UPDLOCK,
  READPAST)`, so that it skips what another transaction locks; a heartbeat and a delete skip in the
  same way. A fenced write decides by the row's latest committed version under its own lock, never
  by a snapshot, so that the fence and the mark are those that a waiting enqueue left.
- **The scope row.** `INSERT … WHERE NOT EXISTS` reads the snapshot, so the second of two claims
  that race for one free scope would insert a duplicate and fail with 2627 once the first committed;
  `UPDLOCK, HOLDLOCK` would take key-range locks, which make claims of neighbouring scopes wait for
  each other. So the primary key ignores a duplicate: the insert waits for the other claim's
  uncommitted row and, once that committed, discards its own with a warning, not an error, or, once
  it rolled back, inserts it. The claim takes an item of a scope only where its own insert added the
  scope row, as `@@ROWCOUNT` of that one-row insert tells, as PostgreSQL's takes it only where
  `RETURNING` of `ON CONFLICT DO NOTHING` returns it: a row that another transaction committed may
  name the very item.
  It inserts the rows one after another in the order of the scope, because `INSERT … SELECT … ORDER
  BY` does not promise the order of its locks.
- **The scoped claim's lock in order.** It chooses the first due item of each free scope on the
  statement's snapshot, as PostgreSQL's does, and locks them in the order of `due_at` and `id`,
  with `CROSS APPLY` of a read `WITH (UPDLOCK, READPAST, FORCESEEK)` under `TOP (@count + 1)`, so
  that it stops locking at its count and one more. Without the forced seek SQL Server turns the
  apply into a hash join over a locking scan, at a large count or under a plan cached for one, and
  locks every due item, which the shared case of the row goal, a small claim whose plan is cached
  first, cannot show; a case of `StaleStatisticsTests` holds it.
- **Stale statistics and parameter sniffing.** S14 writes cases of its own, `Store/StaleStatisticsTests`
  of its project: the four bursts of PostgreSQL's, with their one-second bounds and their results,
  each on a database of its own, whose statistics are taken before the burst and kept by
  `AUTO_UPDATE_STATISTICS OFF`, and each statement run once on a small queue first, because SQL
  Server caches one plan of a statement for every queue, compiled for the values it saw first. One
  case more, on a database of its own and so with a plan of its own: 2000 due items in as many
  scopes, a scoped claim of 300 that waits for an open transaction's scope row of one of its first
  scopes, and meanwhile a claim through another store takes an item beyond the 301st. They are not
  shared cases: taking and keeping statistics and writing a burst are each database's own SQL, and a
  cached plan has no counterpart on PostgreSQL; only the bound would be shared.
- **Durations,** from the architect's review of Stage 2. Every duration of the store, an enqueue's
  delay, a lease, a retry's delay and a retention, is added as whole seconds and the microseconds
  left over, as `SqlServerDatabase.MoveClockAsync` shifts its clock: `DATEADD` takes an `int`, which
  holds the microseconds of about 35 minutes only; for the same reason the look reads its durations
  as microseconds with `DATEDIFF_BIG`. Every time is `SYSUTCDATETIME()`, truncated to the
  microsecond before it is stored, because a cast to `datetime2(6)` rounds. S9's cases of the
  longest durations hold it.
- **Cancellation (Q4).** Once the token of an operation is cancelled, a `SqlException` or an
  `InvalidOperationException` of the driver ends the task cancelled, with an
  `OperationCanceledException` of that token whose inner exception is the driver's; a requeue still
  commits without its token (S9). One place keeps the rule for the store's own transactions, its one
  method for them, as PostgreSQL's `InOwnTransactionAsync`, and the enqueue keeps it as well.
- **The enqueue (W10, from S5).** Of two transactions that enqueue one key at once, the second waits
  and coalesces, or fails as a deadlock victim (1205) or, under SNAPSHOT, with an update conflict
  (3960), never with a unique violation (2601, 2627), which W10 does not document. If the shared
  case at REPEATABLE READ meets 1205 rather than a wait, `ConformanceDatabase` gains
  `public virtual bool IsDocumentedEnqueueError(DbException error) => error.IsTransient;`, which
  `SqlServerDatabase` overrides with 1205 and 3960, because Microsoft.Data.SqlClient does not
  override `IsTransient`, and the case asks it instead: a change of its assertion that the
  coordinator agrees to with this contract.
- **The frame, `SqlServerDatabase`.**
  - `StoreImplemented` is true.
  - `CreateStore(StatementCount statements)`: a store over a data source of its own, whose
    connection string carries an `Application Name` of its own. One subscription to the
    `DiagnosticListener` of Microsoft.Data.SqlClient counts each `Microsoft.Data.SqlClient.WriteCommandBefore`
    of a command whose connection has that name; the begin and the commit of a transaction are no
    commands and count none.
  - `CreateUnreachableStore()`: a store over a data source of port 1 of the loopback address, as
    PostgreSQL's, with a connect timeout of one second.
  - `protected override Task WaitUntilBlockedCoreAsync(DbConnection blocker, CancellationToken
    cancellationToken)`, whose deadline `ConformanceDatabase.WaitUntilBlockedAsync` applies (S12R):
    asks at once, again and again, whether a request of `sys.dm_exec_requests` has the blocker's
    `SqlConnection.ServerProcessId` as its `blocking_session_id`.
  - The data sources of these stores are disposed with the run, as PostgreSQL's.
- **New shared cases**, in S14's tests commit. They state what PostgreSQL's store already does, and
  run there too.
  - Area `Scopes`, question C of the architect's review:
    `A_due_item_locked_by_an_open_transaction_holds_back_its_scope_and_costs_no_statement_until_that_transaction_ends`,
    the scoped form of S7's case of W7. An open transaction enqueues the key of a scope's first due
    item, and the scope's second item is due behind it: no claim takes the second, the worker sends
    no statement until the commit and its wake, and the first item then starts at the cost of its
    claim alone.
  - Area `Scopes`, the row goal:
    `A_scoped_claim_that_waits_for_a_scope_row_keeps_no_item_beyond_its_count_and_one_more_locked`.
    The race of the cases that S12R moved from `ScopeRaceTests`, with a claim of one and a third
    item of a third scope: while that claim waits for the open transaction's scope row, a claim of
    another store takes the third item.
  - Area `Enqueue`, Q4: `An_enqueue_that_waits_for_a_lock_ends_cancelled_when_its_token_is_cancelled`.
    The enqueue of a key that another transaction's uncommitted enqueue added waits; once it waits,
    its token is cancelled, and its task ends cancelled.
  - Area `Claims`, Q4:
    `A_completion_that_waits_for_a_lock_ends_cancelled_when_its_token_is_cancelled_and_writes_nothing`.
    A completion waits for an uncommitted enqueue of its key; once its token is cancelled its task
    ends cancelled, and after that enqueue rolled back the same claim completes the item.
- **Acceptance.** Every conformance case passes on SQL Server 2019 in CI, the exact statement counts
  of the worker cases included, and the cases that write statements per item write them;
  `StaleStatisticsTests` of its project pass. A worker over `SqlServerWorkStore` no longer raises
  `Failed` every `FailureDelay` without end, as it did while `CheckDatabaseAsync` refused.
- **Breaker's targets, in order.**
  1. Two holders never: the suite's concurrent claimers, scoped and not, run again, with claims that
     roll back; no claim fails with a deadlock or a unique violation, also when two claims wait for
     the scope row of a claim that rolls back.
  2. The fence under READ_COMMITTED_SNAPSHOT: a write with a reclaimed fence changes nothing and
     leaves the current holder's scope row; one with the current fence waits for an uncommitted
     enqueue of its key and keeps or applies its mark; no write decided by a snapshot.
  3. Skipping: no claim, heartbeat or delete waits for a caller's lock, at any isolation of the
     caller, SNAPSHOT and SERIALIZABLE included; a claim keeps at most one row beyond its claims
     locked, also at a count of several hundred; `MoreClaimable` exact.
  4. One batch per operation: the exact counts of the W7, W16, Q10, delete and scope cases, and no
     statement while nothing is due.
  5. Time: every comparison on `SYSUTCDATETIME()`, every duration at its whole length to the
     microsecond, no time of the worker sent (rule 12).
  6. Q4 and W10: a cancellation after the call ends every operation cancelled, but a requeue that
     committed; an enqueue fails only with an error that W10 documents.
- **Out of scope.** Versions before 2019; samples on SQL Server, which stay on PostgreSQL; any change
  of the core.

### S15 · The MySQL provider

**Track:** full · **Branch:** `epic-1/sprint-15-mysql` · **Implementer:** Opus 5.5,
`xhigh` · **Needs:** S14.

- **Goal.** `MySqlWorkStore` implements every operation with the SQL of MySQL, and the whole
  conformance suite passes on MySQL 8.4 in CI.
- **Contract, public.** Every member of `MySqlWorkStore`, for a database with no `RETURNING`, no
  partial index and next-key locks at REPEATABLE READ; its remarks lose "Not implemented yet". In the
  contract commit, the sentences that [Changes of the contract](#changes-of-the-contract) lists, in
  `MySqlWorkStore`'s remarks and the "MySQL" section of `docs/storage.md`: the right CREATE TEMPORARY
  TABLES, and the deadlock of the scope row below. If MySqlConnector reports a command cancelled
  through its token as a `MySqlException` rather than an `OperationCanceledException`, the store
  keeps Q4's rule as SQL Server's does, and says so as SQL Server's remarks do. MySqlConnector 3.0
  reports it as an `OperationCanceledException`, whose inner exception is the `MySqlException`
  1317, but S15's breaker found a `MySqlException` 1105, 1317 or -1 in about 1% of claims cancelled
  0 to 4 ms after their call, so the store keeps the rule and the sentence.
- **The schema and the database.** `ApplySchemaAsync`, whose call that fails halfway leaves tables
  behind and is completed by the next call, as S4A documents it. The version-1 script writes its
  version row as its second statement, so the version row alone does not prove the tables exist: S15
  creates each missing table, with `IF NOT EXISTS` or by checking each table. `CheckDatabaseAsync`
  checks binary logging in the statement that reads the schema version: where `@@log_bin` is on, the
  store's session must log in `ROW` format (`@@binlog_format`), or it refuses, naming the setting,
  because a read that skips locked rows is unsafe for statement-based replication (the architect's
  entry 8 after Stage 1).
- **One command per operation** (question B of the architect's review of Stage 3). MySQL has no
  `RETURNING`, so an operation that writes and reports what it wrote sends its statements in one
  `MySqlCommand`, separated by `;`: one round trip, which MySqlConnector traces once. The statements
  pass ids to each other through a temporary table of the session, never through user variables,
  which MySqlConnector refuses unless the application's connection string sets
  `AllowUserVariables`, an option that the store does not own. The table has a primary key, as
  `sql_require_primary_key` asks of every table, and each command empties it first, because a pooled
  connection keeps it when the application turns `ConnectionReset` off; `CREATE TEMPORARY TABLE`
  commits no transaction. A statement reads the table at most once, because MySQL refuses a second
  reference to a temporary table in one statement (1137): a count that the operation needs, such as
  that of `MoreClaimable`, is a result set of its own. The statements of an operation are the body
  of the store's one method for its own transactions, as PostgreSQL's `InOwnTransactionAsync` (the
  architect's review of Stage 2).
  As on the other databases, the row that the claim read beyond its count stays locked until its
  transaction ends.
- **The scoped claim's lock in order.** It chooses the first due item of each free scope by a
  consistent read and locks them in the order of `due_at` and `id`, with locking reads,
  `FOR UPDATE SKIP LOCKED`, until its count and one more; S14's shared case of the row goal holds
  it. The locking reads are a subquery `EXISTS (… FOR UPDATE SKIP LOCKED)` in the `WHERE` of an
  `UPDATE` of the temporary table that marks each row it locked, `ORDER BY` its position and `LIMIT`
  the count and one more, because a derived or `LATERAL` table could record what it locked only in a
  second temporary table, and an `UPDATE` of several tables takes no `LIMIT` (S15, with the
  coordinator's agreement of 1 December 2026).
- **The unscoped claim and the delete,** the coordinator's decision of 1 December 2026, after S15's
  review found that a locking read of an index range locks the first record beyond the range, of
  another queue too, before it sees that the range has ended, so that a concurrent claim of that
  queue skipped its own due item. Each reads its candidates by a consistent read through its index,
  in order, and locks each through the primary key, `FOR UPDATE SKIP LOCKED`, in a subquery that
  `NO_SEMIJOIN` keeps dependent, because as a semijoin MySQL planned a hash join that locked the rows
  of another queue; `LIMIT` counts the rows locked. In a loop of 2,000 claims of a queue beside
  claims of the queue before it, 5 found nothing beside the form of `92eea75` and none beside this
  one.
- **The scope row.** `INSERT … ON DUPLICATE KEY UPDATE item_id = item_id`, one row after another in
  the order of the scope: it waits for another claim's uncommitted row, as on the other databases,
  and a duplicate changes nothing. The claim takes an item only where the scope row names it, as it
  reads it in the command: a count of rows cannot tell its own insert from a duplicate that changed
  nothing, because under `UseAffectedRows` off both count one. Under the store's invariant a committed
  scope row names an item that its claim holds and locked, so a row that names the claim's own
  candidate, which the claim holds locked, is one that it inserted itself. SQL Server's claim keeps
  the rule of its own insert (S14). The two shared race cases whose open transaction committed a row
  naming the contested item, a state that no claim produces, name another item of its scope instead,
  with their assertions unchanged: the coordinator's decision of 1 December 2026, after S15 found
  that the rule fails them. Not `INSERT IGNORE`, which turns other errors, a truncation among them,
  into warnings. Both take a lock on a duplicate that InnoDB keeps as a gap lock when the inserting
  transaction rolls back, so when a claim that inserted a scope row rolls back while two other claims
  wait for that row, one of them is a deadlock victim (1213). That needs three claims that chose
  different items of one scope, and one claim that fails; it costs no guarantee, because the victim's
  claim fails as W12 says and its worker claims again after `FailureDelay`. The limitation is stated
  in one sentence, and nothing is built for it.
- **The enqueue,** the coordinator's decisions of 1 December 2026, after S15's review found that the
  duplicate check of a unique index of the item table kept neighbours waiting, and S15 found that an
  update of the row of a new key, inserted before its item, deadlocked bulk enqueues at REPEATABLE
  READ. The active keys are two tables, as [Changes of the contract](#changes-of-the-contract)
  says. An enqueue is one command, one round trip in the caller's transaction, whose statements
  pass what they found through `LAST_INSERT_ID()`, never through user variables: the key's row is
  inserted, or, where it exists, locked by `ON DUPLICATE KEY UPDATE`, which sets `LAST_INSERT_ID()`
  to a value that no item's id has; then the row that names the item is locked and sets it to the
  item's id, and the item's row is locked and written; otherwise the item and the row that names
  it are inserted. MySQL reads `LAST_INSERT_ID()` once for a statement, so a condition on it that
  fails leaves the statement without a read or a lock. So an enqueue of a new key only inserts, and
  one that meets its key locks three records and no gap; the second of two enqueues of one key
  waits for the first (W10). The command's one result set comes after every statement that can
  wait for a lock, because MySqlConnector cannot end a command whose token is cancelled while a
  statement waits after a result set (the review of round 2); the found item's id and its state
  before the enqueue reach the last `SELECT` as `LAST_INSERT_ID()`, ten times the id plus the state.
  The MySQL section of `docs/storage.md` states the two residues, limitations that the owner
  approved on 1 December 2026: at REPEATABLE READ and SERIALIZABLE, InnoDB may copy the
  record locks of an enqueue that meets its key's rows, or deleted rows of its key not purged yet, as
  gap locks when a page of the key tables splits, so that enqueues of new keys next to the locked row
  wait, and concurrent transactions that each make many such enqueues may deadlock (1213); and when two enqueues race for one new key and the first
  rolls back, the second keeps a gap lock, at READ COMMITTED too, which can reach the first keys of
  the next queue. It also says that a caller that commits after its enqueue failed, against W10, may
  leave an item that no write can end and a second active item of its key; nothing is built for
  that. Each conformance class of the MySQL project has a database of its own, whose cases run one
  after another, so that no other case splits a page next to the locks of a caller's transaction
  that a case holds open. `Store/ActiveKeyTests` of its project, each case on a database of its own, with a third
  session whose snapshot keeps the deleted rows of a key from purge, holds that a caller that
  enqueued an ended key again keeps no delete of the next queue, no fenced write of the next key and
  no enqueue of a new key next to it waiting, at READ COMMITTED, REPEATABLE READ and SERIALIZABLE;
  that the end of a run and an enqueue without a key do not wait for a caller that enqueued the
  first key of a run queue again; that two callers racing for a new key keep no enqueue without a
  key of another queue waiting; and that a requeue beside an enqueue of its key never fails as a
  deadlock. The shared case of 100,000 items enqueued by 20 transactions at once passes 10 of 10.
- **Isolation.** MySqlConnector's `BeginTransaction` sets the isolation of the session, REPEATABLE
  READ where none is named, and MySQL refuses `SET TRANSACTION` once the transaction began (1568),
  so the store cannot set the level of its own transaction alone without a round trip more. A
  transaction that MySqlConnector begins so never inherits the store's READ COMMITTED; only a
  statement outside one, on a pooled connection that the store used, does, unless the pool resets
  its connections, as `ConnectionReset`, on by default, makes it do. The MySQL section of
  `docs/storage.md` says so (the coordinator, 1 December 2026). The store adds no
  `SET SESSION transaction_isolation = DEFAULT`, which could not restore a level that the
  application set on its session.
- **Times.** Every time is `UTC_TIMESTAMP(6)`, never `NOW()`, whose value follows the session's time
  zone (rule 12); a duration is added as microseconds, as `MySqlDatabase.MoveClockAsync` shifts its
  clock. S9's case of the longest durations holds it.
- **Counts of rows.** Every result that the store reads from a count of rows, the status of an
  enqueue or a requeue and a fenced write's `true` or `false`, holds whatever the application's
  connection string sets for MySqlConnector's `UseAffectedRows`, because the store's own operations
  use the application's data source too.
- **Stale statistics.** As S14: `Store/StaleStatisticsTests` of its project, the four bursts, with
  statistics taken by `ANALYZE TABLE` and kept by `STATS_AUTO_RECALC = 0`; MySQL caches no plan, so no
  statement runs on a small queue first.
- **The frame, `MySqlDatabase`.**
  - `CreateStore(StatementCount statements)`: a store over a data source of its own, whose
    `MySqlDataSourceBuilder.UseConnectionOpenedCallback` collects the `ServerThread` of each
    connection it opens. An `ActivityListener` on MySqlConnector's `ActivitySource` counts each
    command or batch whose `db.connection_id` is among them, because the activities name no data
    source, and no BEGIN or COMMIT, whatever MySqlConnector traces of them.
  - `CreateUnreachableStore()`: a store over a data source of port 1 of the loopback address, as
    PostgreSQL's.
  - `protected override Task WaitUntilBlockedCoreAsync(DbConnection blocker, CancellationToken
    cancellationToken)`, as S14's: asks at once, again and again, whether
    `performance_schema.data_lock_waits` has a wait whose blocking transaction,
    `BLOCKING_ENGINE_TRANSACTION_ID`, is that of the blocker's `MySqlConnection.ServerThread`, as the
    thread of that transaction's lock on a table in `performance_schema.data_locks` tells. Its
    blocking thread would not tell: a lock that InnoDB converts from an implicit one, as that of an
    uncommitted insert, carries the thread of the transaction that converted it, the waiting one (S15,
    with the coordinator's agreement of 1 December 2026). `information_schema.innodb_trx` names each
    transaction's session as well, but InnoDB refreshes it only once it was not read for 100 ms, so a
    query that asks again at once reads it stale (S15).
  - Every provider then implements its store, so `StoreImplemented` and its calls go, which ends
    exception X3.
- **Acceptance.** As S14's; besides, a case of its own project tells `Added`, `Coalesced` and
  `KeyActive`, and a fenced write's `true` and `false`, apart with `UseAffectedRows` on and off. The
  latency of claims and retries is measured with the index `moltaro_work_item_ended`, which MySQL
  updates on every change of state, against the retention scan it saves; the index stays only with
  that number. S15 measured it on MySQL 8.4 with two databases that differ by that index alone, each
  beside 200,000 ended items of other queues, in three runs, and the index stays:

  | Operation | With the index | Without it |
  | --- | --- | --- |
  | A claim of 10 | 10.0, 30.2, 11.8 ms | 10.3, 16.1, 9.2 ms |
  | A retry | 9.5, 32.0, 11.1 ms | 10.0, 16.5, 8.9 ms |
  | A look at a queue of 100,000 finished items | 4 to 6 ms | 107 to 133 ms |
  | A delete of 1,000 of them | 25 to 43 ms | 204 to 247 ms |

  The claim and the retry differ within the noise of the commits on that host. A worker over `MySqlWorkStore` no longer raises `Failed` every `FailureDelay` without
  end.
- **Breaker's targets, in order.**
  1. Two holders never under InnoDB's locks: the suite's concurrent claimers, scoped and not, run
     again, with claims that roll back; a deadlock only in the one case stated, never a unique
     violation.
  2. Locking reads: no claim, heartbeat or delete waits for a caller's enqueue, also at REPEATABLE
     READ with its next-key locks; a claim keeps at most one row beyond its claims locked; a fenced
     write decides by the latest row and leaves the current holder's scope row when it is refused.
  3. One command per operation: the exact counts of the worker cases; the temporary table carries no
     id from one operation to the next, also on a connection that the pool did not reset.
  4. Counts of rows: every status and every `true` or `false` under either `UseAffectedRows`.
  5. Time: `UTC_TIMESTAMP(6)` in a session whose time zone is not UTC, every duration at its whole
     length.
  6. The database: `CheckDatabaseAsync` with statement-based logging; `ApplySchemaAsync` after a call
     that failed halfway, and two calls at once.
- **Out of scope.** MariaDB; samples on MySQL; any change of the core.

### S15R · The architect's list after Stage 4

**Track:** refactoring · **Branch:** `epic-1/sprint-15r-joins-and-storage` · **Refactorer:** Opus 5.5, `xhigh`,
raised by the planner because entry 1 is in the zone of claiming, leases and fencing: it fixes the order of the joins of
MySQL's claim and fenced writes · **Needs:** S15.

- **The review** of 1 December 2026 returned four entries, five questions and five places where the documents and the
  code disagree. The planner and the coordinator took the architect's entries 2 to 4 and the record of MySQL's id limit
  as an exception, and with them two of those places: the order of MySQL's locks and the labels that `docs/storage.md`
  cites. The architect's entry 1, the shared case of 100,000 waiting items, is joined to S16, because a refactoring
  removes no test; the notes for later sprints are in the briefs of S16 and S18. A heartbeat of no claims keeps the
  coordinator's decision of 1 December 2026, which a shared case states; the precondition the architect proposed in its
  place is refused. The application of MySQL's schema, the words of an enqueue's errors and the bound of 1,000 claims in
  the provider contract, and a probe of PostgreSQL's cancellations change behavior or the contract's text, so they are
  not S15R's.
- **KISS** (`AGENTS.md`, "Keep It Simple") holds here as everywhere. A change that makes the code larger, more abstract
  or more general than today's case needs is not a refactoring.
- **Entries**, each its own commit, with the build and every test green after it, and no change of behavior, public
  member or assertion; no test is removed.
  1. **MySQL's writes that join the temporary table name their order.** Every `UPDATE` and `DELETE` of `MySqlWorkStore`
     that joins `moltaro_work_step` to `moltaro_work_item` reads `moltaro_work_step AS step STRAIGHT_JOIN
     moltaro_work_item AS item ON item.id = step.id`, as `LockHeldThroughKeySql` fixes its order: the end of a claim
     (`Claimed`), the heartbeat's renewal, both statements of a coalescing completion, the delete of a log item, the
     finish of a run, the retry, the give-up, the release, the requeue and the delete of expired items. Today only the
     optimizer's choice of the temporary table as the driving table keeps these writes from reading, and locking, the
     rows of other items. The planner's `EXPLAIN`s of 1 December 2026 on MySQL 8.4 found each of them driven from the
     temporary table, the item read by `eq_ref` on `PRIMARY`: over 200,000 items with fresh statistics and with
     statistics taken while the tables were empty, over 1,000 items and over 12, with a temporary table of one row, of
     1,000 rows, and of one row after 5,000 or 100,000 were deleted, whose estimate stays near the larger number. So the
     order names the plan that runs today; one comment says why, once. Unchanged: each statement's plan, which the pull
     request shows by `EXPLAIN`, statements per item and every exact count. Not this entry: the deletes that join the
     temporary table to `moltaro_work_scope`, `moltaro_work_active_key` or `moltaro_work_key_item`, which the same
     `EXPLAIN`s found driven from that table where the queue has about one row in it and the temporary table's estimate
     is stale. That is a defect, reported to the coordinator, and its fix is no refactoring.
  2. **The shared test frame states both models.** The head comment of `ConformanceDatabase`, "Building" of `README.md`
     and this plan's rule "Databases" say in one sentence that the suite of PostgreSQL and of SQL Server has one
     database per run, which every test shares, and MySQL's one database per test class, whose cases run one after
     another (S15); a comment of the frame that says "the run" where it means that database says "the database".
     `ConformanceDatabase.WaitUntilBlockedAsync` takes the number of sessions it waits for, one where a case names none
     (an overload, because the token comes last), and so does its core: `MySqlDatabase`'s own overload goes, and
     PostgreSQL's core counts the waiting sessions as MySQL's does. `SqlServerDatabase` keeps its form of several
     blockers and one session left out, and applies `Deadline` through the base, so that one place applies it.
     Unchanged: what each case waits for, and every assertion.
  3. **`docs/storage.md` keeps what an application sets up or observes.**
     - The provider contract gains one bullet, "Cancellation": once the token of an operation is cancelled, a failure
       of the driver ends the task cancelled, with the driver's exception as its inner one, and a requeue that committed
       completes, as `IWorkStore` states for every store (Q4). The sections of SQL Server and MySQL keep only the forms
       in which their driver reports a cancellation.
     - A heartbeat's claim "in neither list" is said once, not under "The fence" and again below the table.
     - Each provider's section keeps what an application must set up or will observe: the version, the database and
       its settings, the script, the rights, the isolation, the errors, what the tables of its schema mean, the
       limitations the owner approved, and the driver's forms of a cancellation. MySQL's "The active keys" and "The
       enqueue" lose the mechanics of their locks, which the store's comments and the schema script keep. What its two
       tables of the active keys mean stays, and each of the four limitations the owner approved on 1 December 2026
       keeps its substance: the gap locks of a page split, the race of a rollback, the commit after a failed enqueue,
       and the limit of the enqueue's ids.
     - The order of MySQL's locks is stated in the store's comments as the one rule that holds: the key's row first,
       but a requeue locks the dead item's row first. The comments of `WriteHeldAsync` and `EnqueueKeyedSql` say today
       that every operation locks the key's row, the row that names the item and the item's row in that order, while
       the delete of expired items locks the item's row before the row that names it: harmless, because the key's row
       comes first, but a reader who checks it finds the mismatch. The same sentence of `docs/storage.md` goes with the
       mechanics.
     - The MySQL section says that an enqueue leaves the session's `LAST_INSERT_ID()` at a value of the store's, so
       that an application that needs the id of its own insert reads it before the enqueue.
     - It cites no label of this plan: its three W10 point to the contract's "Errors" instead.

     Unchanged: every guarantee and limitation it states, and the words of "Errors" on an enqueue, which are not this
     sprint's.
  4. **MySQL's id limit is exception X4.** [Exceptions to the rules](exceptions.md) records under "In force" the
     departure from principle 10 that the owner approved with S15's limitations on 1 December 2026, and confirmed as this
     exception the same day: the enqueue carries
     the item it meets through `LAST_INSERT_ID()` as ten times its id plus its state, a limit that the code fixes and no
     column, so every enqueue that meets its key fails with 1690 above the id 922,337,203,685,477,580. Why: MySQL has no
     `RETURNING`, and the store passes no value through user variables. Kept small: only an `AUTO_INCREMENT` set that
     high by hand reaches it. Since S15; permanent.
- **To read.** [The refactoring sprint](process.md#the-refactoring-sprint); S15's brief; `docs/storage.md`;
  [exceptions to the rules](exceptions.md).
- **Acceptance.** From `src`, `dotnet build`, `dotnet test` on the three databases and
  `dotnet format --verify-no-changes` pass after each commit. Every statement figure and exact count of S6 to S15 is
  unchanged, and so is each plan of entry 1, which keeps the latencies that S15 measured. No other entry touches a
  measured path.
- **Out of scope.** The architect's entry 1, joined to S16; the deletes that this sprint's entry 1 leaves out; the
  application of MySQL's schema and its cancellation; the words of an enqueue's errors and the bound of 1,000 claims in
  `IWorkStore` and `docs/storage.md`; a probe of PostgreSQL's cancellations. Each changes behavior or the contract's
  text, and goes where the coordinator or the owner decides.

### S15A · MySQL's joins to the tables of scopes and keys, its schema script run as it is, and a probe of PostgreSQL's cancellations

**Track:** full · **Branch:** `epic-1/sprint-15a-joins-and-schema-script` · **Implementer:** Opus 5.5, `xhigh`,
because the fix of the joins changes the deletes of MySQL's fenced writes and of its retention, in the zone of claiming,
leases and fencing, and a failed probe changes the cancellation of every operation of PostgreSQL's store ·
**Needs:** S15R.

- **Goal.** The owner's sprint of 1 December 2026, after the architect's review of Stage 4. No write of MySQL's store
  that joins its temporary table reads, or waits for, a lock of another item's key or scope, whatever the temporary
  table's estimate. MySQL's schema script is applied as it is, and `ApplySchemaAsync` ends cancelled once its token is.
  The provider contract states the errors of an enqueue as every store keeps them, and the bound of 1,000 claims. A
  breaker probes PostgreSQL's cancellations, and S15A fixes what it finds.
- **Contract, public,** in the contract commit, each listed under [Changes of the contract](#changes-of-the-contract):
  - MySQL's version-1 script creates each table with `CREATE TABLE IF NOT EXISTS` and writes its version row last,
    after the last table. Its head comment, the remarks of `MySqlWorkStore.SchemaScript` and `ApplySchemaAsync`, and the
    MySQL section of `docs/storage.md` say that the script applied again completes what a run that failed halfway left,
    and that the version row proves the tables. The schema and its version do not change.
  - The errors of an enqueue, in the same words in the remarks of `IWorkStore.EnqueueAsync` and
    `WorkTransaction.EnqueueAsync`, in W10 and in "Errors" of `docs/storage.md`: "A database error that ends the enqueue reaches the caller through the task, as the driver's
    `DbException`, and the transaction is as its database leaves it: rolled back, aborted, or with that statement alone
    undone. The provider retries neither that statement nor the transaction. Inside its statement it may handle one
    error itself: the duplicate key that a concurrent enqueue of the same key causes once that enqueue committed, which
    it takes as an enqueue into that item. Each provider documents which errors its enqueue can raise at which
    isolation." "Errors" keeps its sentence that the caller rolls back and retries its transaction, and the one on a
    requeue.
  - At most 1,000: the parameter `count` of `IWorkStore.ClaimAsync` reads "The most items to claim; at least 1 and at
    most 1,000, the most lanes of a worker.", the parameter `claims` of `HeartbeatAsync` "The claims whose leases are
    renewed: each claim once, and at most 1,000, the most lanes of a worker; the core never passes one twice.", and the
    provider contract of `docs/storage.md` gains the bullet "**Bounds.** A claim is asked for 1 to 1,000 items and a
    heartbeat gets at most 1,000 claims, as many as a worker has lanes (`WorkWorkerOptions.Lanes`); a provider may rely
    on it."

  These are the owner's decisions of 1 December 2026, after the architect's review of Stage 4. A probe that fails adds
  the sentences its fix needs, listed in the same way.
- **The joins to the tables of scopes and keys.** S15R named the order of every write that joins `moltaro_work_step`
  to `moltaro_work_item`; the deletes that join it to the other tables were left out as a defect. They are the delete of
  the scope row that ends a hold (`EndingHold`) and the two deletes of a dead coalescing item's key rows in the delete of
  expired items (`DeleteExpiredCoalescingSql`).
  - **What the planner found.** The `EXPLAIN`s of 1 December 2026 on MySQL 8.4 found these deletes driven from the scope
    or key table, by `ref` on the queue, when the queue has about one row there besides the item's own and the
    temporary table's estimate is stale. The estimate stays near the most rows the table held, and a connection that the
    pool does not reset (`ConnectionReset` off, which the store supports) keeps it from an earlier operation. An estimate
    left by 300 rows flipped the delete of a dead key over a queue of three keys; one of 3,899 flipped the delete of a
    scope row over two scope rows.
  - **What goes wrong.** Such a delete reads, and locks, every row of its queue in that table, and waits for any row that
    another transaction holds. By hand, a delete of expired items waited for a caller's enqueue of a live key of its
    queue and failed with 1205 after the lock-wait timeout. `docs/storage.md` says that no delete waits for the caller's
    transaction.
  - **The fix.** Each of these deletes reads `moltaro_work_step AS step STRAIGHT_JOIN <table> ON …`, and so do the two
    deletes of `FreeKey`, which read their key's rows by the whole primary key today, so that every `UPDATE` and `DELETE`
    that joins the temporary table names it first. The comment of `Step` says so of every table. With it, the same
    `EXPLAIN`s read the temporary table first and the other table by `eq_ref` or `const` on `PRIMARY`.
- **The schema script run as it is.** `ApplySchemaAsync` reads the version where the version table has its row: its own
  version changes nothing, and another is refused as today.
  - **Otherwise** it runs `SchemaScript` as it is, in one command, as `MySqlDatabase` already applies it, and then reads
    and checks the version. `IF NOT EXISTS` completes what a call, a script or a migration tool that failed halfway left,
    so S4A's rule on such a call and D11 stay true.
  - **Two calls at once.** A table that the other call created meanwhile is no error, and the duplicate of the version
    row (1062) is the other call's: the call goes on and checks the version.
  - **Cancellation.** Once its token is cancelled, a `MySqlException` ends the task cancelled, with that exception as its
    inner one (Q4), as for every other operation of the store. Today `ApplySchemaWhereMissingAsync` runs outside the
    store's one method for its own transactions, without its catch, so such an exception faults the task.
  - **What goes.** The parser goes: `SplitSchemaScript`, `SchemaStatements`, the matching of the `CREATE TABLE` names,
    and what only they need.
  - **The check.** `CheckDatabaseAsync` checks what it checks today. Because the version row proves the tables, it may
    read the version alone, if that is simpler.
  - **Forced edit.** The script's change forces one edit of a test, which changes no assertion.
    `ApplySchemaTests.A_call_after_one_that_failed_halfway_creates_the_missing_tables` cuts the script before
    `CREATE TABLE IF NOT EXISTS moltaro_work_item`, and its comment says that the version table exists without its row.
- **New cases,** in the tests commit, skipped with the shared reason until the implementation commit. The pull request
  shows that each of the first two fails at S15R's head.
  - MySQL project, `Store/SessionTests`, beside its case of a pool that does not reset its connection:
    `A_delete_on_a_connection_that_the_pool_did_not_reset_waits_for_no_lock_of_another_key_of_its_queue`.
    - A store over a data source with `ConnectionReset` off and `MaximumPoolSize` 1 first claims a batch of 1,000 items
      of another queue. The case keeps that operation large enough to fail before the fix.
    - A coalescing queue has two dead items whose dead retention has passed, and a waiting item of a third key.
    - A caller enqueues that third key again in an open transaction.
    - The store's delete of expired items deletes the two within `Deadline`.
  - MySQL project, `Store/SessionTests`:
    `A_completion_on_a_connection_that_the_pool_did_not_reset_waits_for_no_lock_of_another_scope_of_its_queue`. As
    above, but over a scoped queue with two held items of two scopes. An open transaction locks the second scope's row,
    as a claim or a fenced write of that item holds it for a moment. The store completes the first item within
    `Deadline`.
  - MySQL project, `Store/ApplySchemaTests`: `An_apply_that_waits_for_another_transaction_ends_cancelled_when_its_token_is_cancelled`.
    - The call waits for an open transaction that holds the version table, for example by inserting the version row. The
      case observes that wait in `performance_schema`.
    - The call's token is cancelled, and its task ends cancelled. Once that transaction rolled back, a new call completes
      the schema.
    - MySqlConnector reports a cancellation as its own error in about one case in a hundred (S15's breaker), so this
      case may pass before the fix. The review holds the catch, and the breaker's burst holds the form.
  - Shared, area `Claims`: `A_claim_of_1000_items_and_a_heartbeat_of_their_1000_claims_succeed`, the bound that the
    contract now states.
    - The queue has 1,001 waiting items. A claim of 1,000 takes 1,000 and reports more claimable, and a heartbeat of the
      1,000 claims renews them all.
    - On SQL Server it holds the 2,002 parameters of the heartbeat.
- **Acceptance.**
  - Every conformance case passes on PostgreSQL, SQL Server and MySQL in CI, with its exact counts and statements per
    item. So do the cases of each provider's project, `StaleStatisticsTests` among them. The samples run.
  - The first two new cases fail at S15R's head and pass at S15A's.
  - `EXPLAIN` of every changed delete reads the temporary table first, in the planner's setups.
  - The parser is gone, and the cases of the area Schema, `ApplySchemaTests` and `SchemaScriptTests` pass.
  - The words of the errors and the bound stand, the same, in each of their places.
- **Breaker's targets, in order.**
  1. **The joins and their neighbours.** The breaker uses a connection that the pool did not reset, after operations
     that leave the temporary table's estimate large: a claim of 1,000, a scoped claim over a backlog, a delete of a
     large batch, a heartbeat of many claims.
     - No claim, heartbeat, fenced write, requeue or delete waits for a lock of another item, key or scope of its queue.
     - It tries queues of one, two and three rows in each table, with the caller at READ COMMITTED and at REPEATABLE
       READ.
     - Every write that joins the temporary table reads it first.
  2. **PostgreSQL's cancellations.** The breaker sends bursts of every operation of `PostgreSqlWorkStore`, cancelled
     0 to 4 ms after the call, beside concurrent claims, writes and enqueues. Each task ends cancelled, or completes once
     its work is done, as a requeue that committed does; none faults with an error of the driver.
     - If a probe fails, S15A keeps Q4 in PostgreSQL's store as SQL Server's and MySQL's stores keep it: in its one
       method for its own transactions, its enqueue and its `ApplySchemaAsync`.
     - The fix comes with a case of the suite that states it.
     - The remarks of `PostgreSqlWorkStore`, "Cancellation" and the PostgreSQL section of `docs/storage.md` name the
       driver's form.
  3. **MySQL's `ApplySchemaAsync`.**
     - After a call or a script that failed halfway, at each of its statements, the next call completes the schema.
     - Two or three calls at once, and a call beside a migration tool's run of the script, all end with the schema in
       place, never with an error.
     - A cancellation 0 to 4 ms after the call ends the task cancelled, never faulted, and the next call completes the
       schema.
     - Another version is refused.
- **To read.** The briefs of S15 and S15R; `docs/storage.md`;
  [Q4](open-questions.md#q4-a-cancellation-that-the-sql-server-driver-reports-as-its-own-error); S4A's entry
  "`IWorkStore.ApplySchemaAsync`" under [Changes of the contract](#changes-of-the-contract).
- **Out of scope.**
  - The index of scoped queues and the scoped claim's seek, which are S16A's.
  - The scripts of PostgreSQL and SQL Server.
  - MySQL's limitations that the owner approved.
  - The shared case of 100,000 waiting items, which is S16's.
  - Any change of the core's behavior.

## Stage 5: measured, explained, released

The planner completes these briefs from what the epic taught; they have no public contract but S16A's index, which the
owner's rule of 1 December 2026 adds to the three schemas.

### S16 · The measurements and the explanations

**Track:** light · **Branch:** `chore/epic-1-measurements-explanations` · **Author:** Opus 5.5, `high`, an agent with
no other role in the epic · **Needs:** S15A, and the light-track change that reworks `README.md` for its readers
(`docs/readme-for-users`), merged first, so that the two do not conflict.

- **Goal.** Three things, from what the epic taught (the planner, 4 December 2026).
  - **The figures.** The figures of concept §9 per provider, and the numbers of the owner's rule on the index of scoped
    queues.
  - **The program.** `Moltaro.Work.Measurements`, a console program on the public API that measures times. It is not
    packed and not a test project, and it is started by hand.
  - **The explanations.** In `docs/explanations`, as Markdown and as a self-contained HTML page each:
    - E1 "How an item is claimed, leased and fenced", animated;
    - E2 "How a worker wakes without polling", animated;
    - E3 "The three shapes", animated;
    - E4 "How the library is built", a still figure of the packages and their dependencies.

    Each animated page plays on its own, and the reader steps through it with a caption for each step.
  - **The README diagrams.** The six diagrams of the shapes in `docs/images`, light and dark, which `README.md` shows,
    are animated inside their SVG with CSS, as the diagrams of Moltaro.Signals' README are, from the same steps as E3
    (the owner, 1 December 2026).
  - **S17.** The sprint carries S17, which the owner merged into it on 29 November 2026.
- **The owner's rule on `README.md`** (4 December 2026). The owner struck out its section "Status", one paragraph of
  about 3,200 characters, as internal information nobody could read. Every text that S16 adds to `README.md` follows
  that rule:
  - short paragraphs or lists;
  - nothing about stages, sprints or the process.

  S16 adds two things there and nothing else:
  - a short section of the figures: a table of one row per provider, with one line naming the processor, the system
    and the versions, never a host;
  - a link to each explanation, in the list of documents.

  The coordinator records the figures from its own run of the program.
- **Where each figure is measured, once.** A statement count is exact: the rule "Statements" of `docs/storage.md` and
  the worker's rules fix it, and no machine changes it. A time is not. So a test asserts each count, the program
  measures each time, and the program counts no statement. Concept §9 says so, in the words the owner chose on 4
  December 2026.

  | Figure | Where | How |
  | --- | --- | --- |
  | Statements per item of the claim and the completion of a batch (concept §9) | `ClaimsConformance`, asserted | One for the claim of a batch of 10, one for its heartbeat, one for each completion: 1.1 per item on every provider |
  | Statements of an idle queue (concept §9) | `WorkerConformance.An_idle_worker_sends_no_statement_before_its_idle_bound_and_one_then`, asserted | One look per idle bound and none between, as principle 5 asks |
  | From a due time to the start of the handler (target: one second) | The program | 20 items, each due 2 s after its enqueue, to an idle worker: the median and the largest delay after the due time |
  | From a commit and its `WakeAsync` to the start of the handler (target: one wake-up) | The program | 20 commits to an idle worker: the median and the largest time from the commit to the start |
  | An item whose holder died (W7) | The program | A claim with a lease of 2 s that is never completed, beside an idle worker whose idle bound is 10 s: the time from the lease's end to the start, at most that idle bound |
  | A look over 100,000 waiting items | The program | The mean of ten looks at the unscoped backlog after one more, as the shared case measured it until now |
  | Enqueues per second | The program | The rate at which each backlog was written |
  | The owner's rule on the index | The program | As "The index of scoped queues" says |

- **The cases of the suite that write figures.** They become tests of what they show, or go. With these changes, which
  this brief records, the coordinator agrees to the change of their assertions; each commit says why.
  - `ClaimsConformance.The_time_of_a_look_over_100000_waiting_items_is_written_to_the_output` goes. The program
    measures the look, and the case named for its guarantee replaces it, as "The case of many new keys" says.
  - `ClaimsConformance.The_statements_per_item_of_the_claim_the_heartbeat_and_the_completion_of_a_batch_are_written_to_the_output`
    asserts the counts it writes today: one statement for the claim of the batch, one for its heartbeat, one for each
    completion. It is named for that, for example
    `A_batch_costs_one_statement_for_its_claim_one_for_its_heartbeat_and_one_for_each_completion`.
  - `RetriesConformance.The_statements_per_item_of_a_retry_a_release_a_give_up_and_a_requeue_are_written_to_the_output`
    and `ScopesConformance.The_statements_per_item_of_a_scoped_claim_and_of_the_writes_that_end_its_holds_are_written_to_the_output`
    assert their counts in the same way: one statement for each write, and one for the scoped claim of a batch. Each
    is named for what it asserts.
  - `RetentionConformance.A_locked_expired_item_while_woken_items_run_costs_no_delete_between_idle_bounds` keeps its
    name. It asserts the count it writes today, four statements per woken item: a claim, a completion and two looks.
    Without that assertion, nothing holds the "no delete" of its name.
  - `WorkerConformance.The_statements_per_item_of_one_worker_of_one_lane_and_of_two_workers_that_share_a_burst_are_written_to_the_output`
    goes.
    - Its guarantee is held by `Two_workers_of_one_lane_each_share_a_commit_of_three_items_without_waiting_for_an_idle_bound`
      and by the exact counts of the cases of W16.
    - Neither of its figures is one of concept §9's.
    - Two workers' count varies with which of them wakes: 2.5 and 2.6 in three runs on PostgreSQL.
  - The four cases of each provider's `StaleStatisticsTests` stay as they are, as tests of their bound of one second.
    The time they write is the diagnosis of a failure, not a figure, and no document cites it.
  - The planner ran the cases on PostgreSQL on 4 December 2026, three times, and the counts did not vary: 0.1, 0.1
    and 1; 1, 1, 1 and 1; 0.1, 1, 1, 1 and 1; and 4.

    Before a count becomes an assertion, the author shows it the same in 10 runs on each provider. A count that differs
    between runs or providers stays a figure the case writes, and the author reports it.
- **Counting statements.** `StatementCount` and the three frames' ways of counting stay where they are:
  - Npgsql's tracing filter;
  - SqlClient's `DiagnosticListener` through the Application Name;
  - MySqlConnector's `ActivitySource` through the connection's id.

  The program counts nothing, so it needs none of them. Moving them into `Moltaro.Work.TestSupport` would give every
  test project the three drivers and the program a dependency on xUnit. Copying them would keep about 150 lines twice.
- **The program.**
  - **The project.** `src/Moltaro.Work.Measurements`, in the solution, `IsPackable` false. It references the core, the
    three providers and the package Moltaro.Signals, and its worker waits on an in-process `SignalHost`, as sample 03
    does. One file
    per type, as everywhere; it follows the zone "Hosting, samples, tests, measurements" of `AGENTS.md`.
  - **How it runs.** `dotnet run --project Moltaro.Work.Measurements -c Release` measures each provider whose variable
    is set: `MOLTARO_WORK_POSTGRESQL`, `MOLTARO_WORK_SQLSERVER`, `MOLTARO_WORK_MYSQL`. It names each variable that is
    missing and goes on without that provider.
  - **Databases.** On each server it creates a database of its own, applies the schema with `ApplySchemaAsync`, and
    drops the database at the end, also after a failure.
  - **Output.** Plain text, one block per provider. A head names the processor, the system, the .NET runtime, the
    database server's version and the driver's version, never a host. Then one line per figure of the table above, and
    the outcome of the owner's rule.
  - **Bound.** No wait is without a bound. The run takes about half an hour for the three providers on the planner's
    host, most of it the backlogs and the drains.
- **The backlogs.** Six of them: on each provider, 100,000 due items without a scope, and 100,000 in 1,000 scopes,
  100 per scope.
  - **The writer.** Each backlog is written through the public API, as an application writes it: 20 transactions at
    once, each joining a `WorkClient` and enqueuing 5,000 items of new keys, due at once, then committing. So it is the
    same on every provider, MySQL's rows of the active keys included, and no SQL of the program writes a table of the
    store. The rate is a figure, enqueues per second.
  - **SQL Server's slowness: the cause.** The planner found it on 4 December 2026 by the process's rule on a measured
    fall, on SQL Server 2019 CU (15.0.4510) in a container with 20 processors and 8 files of tempdb.
    - Every enqueue's batch declares a table variable, and concurrent batches wait for each other on the pages of
      tempdb that create it.

      | Measure | SQL Server | PostgreSQL | MySQL |
      | --- | --- | --- | --- |
      | One enqueue on one connection | 2.2 ms | 1.1 ms | 1.2 ms |
      | `SELECT 1` on one connection | 0.9 ms | 0.7 ms | 0.7 ms |
      | One enqueue in each of 20 transactions at once | 12.3 ms | 1.6 ms | 3.4 ms |

    - The waits during the concurrent run: page latches, 154 s of the run's 250 s of session time. Nearly all of them
      were on pages of tempdb (database 2): about 5,300 samples there against 18 in the probe's database.
    - The control: 20 sessions that each ran 1,000 batches declaring a table variable took 11.0 ms per batch per
      session. Without the table variable they took 1.7 ms.
  - **SQL Server's slowness: what follows.**
    - The cause is known, and no requirement of the concept is missed, because the targets of §9 name no enqueue rate.
      So the process asks no stop: the fall is reported.
    - The author measures SQL Server's backlog writer once more, on a SQL Server container of its own. That container is
      started with `MEMORY_OPTIMIZED TEMPDB_METADATA = ON`, which SQL Server 2019 offers against this contention. The
      shared container is not restarted.
    - The pull request gives both rates. What follows from them is the owner's.
    - **The owner's decision** (4 December 2026). On a container of its own, run back to back, SQL Server wrote 1,213
      and 1,920 enqueues per second with memory-optimized tempdb metadata, and 1,262 and 109 without it, the 109 an
      outlier of the loaded machine: the setting brought no clear gain. So `docs/storage.md` states the slowness and its
      cause, and an enqueue without the table variable is planned after the first release, not in this epic.
  - **Time.** A backlog takes about 10 s to write on PostgreSQL, 20 s on MySQL and 60 to 70 s on SQL Server.
- **The index of scoped queues** (the owner's rule of 1 December 2026). On each provider the index is added where one
  scoped claim of a batch takes more than 100 ms, or where the scoped drain takes more than twice as long as the unscoped
  one; otherwise the linear cost stays stated in `docs/storage.md`.
  - **One scoped claim of a batch.** On the full scoped backlog, ten claims of 20 through the store, each batch
    completed before the next claim: the median.
  - **The drains.** One worker of 20 lanes, whose handler completes at once, from its start to the last completion.
    - The unscoped drain runs to its end and takes U.
    - The scoped drain runs to its end, or stops once it has taken twice U. A drain that stopped meets the second
      criterion, so no drain runs longer than the rule needs. A stopped drain reports how many items it drained.
    - **Where the claim meets the rule, no drain runs** (the owner, 4 December 2026). Once a provider's scoped claim
      takes more than 100 ms, the rule's outcome cannot change, so the program runs neither drain there and says so. On
      the author's machine, loaded by other work, PostgreSQL's drains had taken 47 minutes, and MySQL's unscoped drain
      ran at about 6 items per second.
  - **The outcome.** The coordinator applies the rule and reports the figures and the outcome to the owner.
    - The coordinator's run of 4 December 2026, on a machine that ran nothing else, measured the median scoped claim
      at 1,109.6 ms on PostgreSQL, 297.4 ms on SQL Server and 508.2 ms on MySQL. The author's run on the machine
      loaded by other work had measured 132.3, 326.8 and 626.2 ms.
    - The rule is met by the scoped claim on all three providers, so S16A adds the index on each, and no drain ran.
  - **Where the rule adds the index,** the work goes into S16A, a sprint on the full track with a breaker after S16:
    - the index in the three version-1 scripts;
    - a scoped claim and a look that no longer read every due item of the queue, as S16A's brief says;
    - the drain measured again;
    - two cases of `RetriesConformance` that load breaks, fixed in its commit of the tests (the owner, 4 December
      2026). Both are older than S16, and neither disproves a guarantee:
      - `A_handler_that_ignores_its_token_after_the_attempt_timeout_loses_the_item_to_the_next_claim` hangs when a
        statement fails before its `try`, because then nothing ends the handler, and the worker's dispose waits for it.
        Its `try` starts right after the worker starts; no assertion changes.
      - `An_item_that_keeps_failing_is_retried_after_a_doubling_backoff_and_is_dead_after_its_attempt_limit_with_its_text`
        fails when more than a second passes between the retry's write and the next look, because the database's clock
        runs on while the test's clock stands. Its two margins grow from 1 s to 5 s: a delay that did not double still
        fails, and `AttemptPolicyTests` holds the exact doubling.

    That is the owner's decision of 1 December 2026, after the architect's review of Stage 4. The architect expected the
    rule to trigger: on its host one scoped claim over 5,000 due items took 30, 74 and 61 ms on PostgreSQL, SQL Server
    and MySQL, about 0.6 to 1.5 s at 100,000. S16 itself adds no index.
- **The case of many new keys,** which replaces the shared case of 100,000 waiting items. The planner joined it from the
  architect's review of Stage 4 on 1 December 2026.
  - **Why it is needed.** That case took most of each provider project's run: 73.7 of 78.8 s on SQL Server, 21.1 of
    27.2 s on MySQL, 10.5 of 14.1 s on PostgreSQL. It is also MySQL's only test of 20 transactions that enqueue new keys
    at once at REPEATABLE READ, on which S15's "passes 10 of 10" rests.
  - **The new case.** In `EnqueueConformance`:
    `Many_new_keys_that_concurrent_transactions_enqueue_at_the_default_isolation_all_commit`. Several transactions at
    once, each at the isolation its connection gives it, each enqueue new keys and commit; every item is then waiting.
  - **Its size.** The case has the fewest transactions and keys at which both hold:
    - a mutation of today's MySQL enqueue fails with 1213 in each of 10 runs;
    - today's enqueue passes 10 of 10 on each provider, with no 1213 on MySQL.
  - **The mutation.** S15's form updated the row of a new key that the caller had inserted, before its item. That form
    was never committed: `92eea75` has the unique index of the item table, and `9267a93` already the two tables of the
    active keys.
    - So the mutation inserts the row of `moltaro_work_key_item` before the item, with a placeholder, and sets the
      item's id into it after the item's insert.
    - The pull request describes the mutation and its 10 runs. No commit keeps it.
- **The explanations.** Each is written for a reader who knows the concept, not the code, and Moltaro.Signals'
  `docs/explanations` are their model.
  - **Each animated HTML page** plays on its own, steps back and forth with buttons, shows the step's caption, and lists
    every step as text under "All steps as text". The captions are that list.
  - **E1** stays at the level of the provider contract of `docs/storage.md`: the claim, the fence, the lease, the
    heartbeat, a lease that ends, the claim again with a new fence, the refused write of the old holder, and the scope's
    row. It shows no SQL. Each step names the conformance case that holds it.
  - **E2** takes each of its steps from one transition of the internal `WaitState`: `Looked`, `Claimed`, `Retried`,
    `HandOnReached`, `Deleted`, `IsLookIdleBoundOld` and the kinds of deadline of `GetDeadline`. It shows them in its
    main cases: an idle worker, a commit and its wake, a due time, a claim that fills the lanes and hands on (W16), a
    due item that a transaction locks (W7), the look under a backlog (Q10) and the delete pass. Each step cites the test
    of `Moltaro.Work.Tests/Policy` that holds it, and the worker's conformance case where one does.
  - **E3** has the steps of the three diagrams as `README.md` shows them when S16 starts, so that neither their
    alternative texts nor `README.md` change.
  - **E4** is the still figure of principle 12: the five packages, their dependencies on .NET, Moltaro.Signals and the
    three drivers, and nothing that depends on an application.
- **The six diagrams** keep what they show and gain only motion: CSS `@keyframes` inside each SVG, with
  `prefers-reduced-motion: reduce` showing the still figure.
  - **The rule that keeps them in agreement.** E3's Markdown words the steps. E3's HTML lists the same sentences, in the
    same order, under "All steps as text". Each diagram moves through the same steps, and its `<desc>` names them.
  - **Light and dark.** The light and the dark file of a diagram differ in nothing but their `<style>` blocks.

  No build checks this, because the HTML opens from disk without one; the acceptance makes it checkable by hand.
- **Documents.**
  - **`docs/storage.md`.** Its sentence that "a measurement of draining such a backlog is planned" says instead what
    was measured and that the rule's outcome is in `README.md`. Where the rule adds no index, the linear cost stays
    stated.
  - **The lists of documents.** `docs/README.md` and `AGENTS.md` drop "planned" from `docs/explanations`.
- **Track and commits.** Light: no library code changes.
  - **Tests.** The changes of tests state behavior that exists and is already tested, so the full track's order of
    contract, tests and implementation has nothing to order. The case of many new keys is committed after its check
    against the mutation.
  - **Commits.** One per area, so that the review can follow them:
    - the cases of the suite;
    - the program;
    - each explanation;
    - the diagrams;
    - the documents.
  - **Review.** One independent reviewer at `xhigh`, and no breaker.
- **To read.** Concept §9; `docs/storage.md`, "Statements" and "What waiting costs"; `Moltaro.Work/Policy/WaitState.cs`
  and its tests; S15's brief on the case of 100,000 items; Moltaro.Signals' `docs/explanations` and `docs/images`.
- **Acceptance.**
  - From `src`, `dotnet build`, `dotnet test` on the three databases and `dotnet format --verify-no-changes` pass. The
    samples run.
  - **The cases of the suite.**
    - No case's name ends in `_written_to_the_output`.
    - Each count that became an assertion was shown the same in 10 runs on each provider.
    - The case of many new keys passes 10 of 10 on each provider, with no 1213 on MySQL. The pull request shows the
      mutation failing with 1213 in each of 10 runs at the case's size.
  - **The program.**
    - `dotnet run --project Moltaro.Work.Measurements -c Release` with the three variables ends, drops its databases,
      and prints every figure of the table for each provider, with the rule's outcome. Without a variable it names that
      variable.
    - The coordinator runs it once itself, and records the figures in `README.md` under the owner's rule of 4 December
      2026.
    - SQL Server's backlog writer is measured once more on a container with memory-optimized tempdb metadata, and the
      pull request gives both rates.
  - **The explanations.** Four explanations, each as a `.md` and a self-contained `.html` that opens from disk with
    nothing loaded from elsewhere. E1 to E3 play on their own and step back and forth. Each step names the test that
    holds it.
  - **Agreement.**
    - With their tags taken out, E3's "All steps as text" and E3's Markdown steps compare equal.
    - The light and the dark file of each diagram compare equal once their `<style>` blocks are taken out.
    - The reviewer checks both forms of each explanation against the code, the concept and `docs/storage.md`.
  - **`README.md`** gains only the section of the figures and the links. Both are short lists or a table, and neither
    names a stage, a sprint or the process.
- **Out of scope.**
  - Tests gated on times.
  - An index or any change of the library's SQL, which is S16A's if the rule triggers.
  - A change of SQL Server's table variables, which the owner planned after the first release (4 December 2026).
  - Any change of behavior.

### S16A · The index of scoped queues

**Track:** full · **Branch:** `epic-1/sprint-16a-scoped-index` · **Implementer:** Opus 5.5, `xhigh`, because it
rewrites the scoped claim and the next claimable time of every store, in the zone of claiming, leases and fencing and
in the providers' SQL · **Breaker:** Opus 5.5, `xhigh` · **Needs:** S16, and the light-track change that runs each
provider's `StaleStatisticsTests` alone (#29), both merged.

- **Goal.** The owner's rule of 1 December 2026 adds the index of scoped queues on all three providers, because one
  scoped claim of 20 took more than 100 ms on each in the coordinator's run of S16. S16A adds the index to the three
  version-1 scripts, and rewrites the scoped claim and the next claimable time of each store so that neither reads every
  due item of its queue. Every guarantee of scopes and every exact count stays as it is.
  - **The target.** On each provider one scoped claim of 20 over the owner's backlog takes at most 100 ms, and the
    scoped drain at most twice the unscoped one: the rule's own thresholds (the owner, 5 December 2026, on question 2
    of the planner). The coordinator measures both on a quiet machine and records them in `README.md`.
  - **The retries cases.** The sprint also fixes the two cases of `RetriesConformance` that load breaks, as S16's brief
    recorded them.
- **Where it starts.** S16's figures, from the coordinator's run of 4 December 2026 on a machine that ran nothing else:

  | Figure | PostgreSQL | SQL Server | MySQL |
  | --- | --- | --- | --- |
  | One scoped claim of 20 over 100,000 due items in 1,000 scopes, the median of 10 | 1,109.6 ms | 297.4 ms | 508.2 ms |
  | A look over 100,000 waiting items without a scope, the mean of 10 | 23.3 ms | 14.4 ms | 18.1 ms |

  - **The claim today.** It sorts every due item of the queue that has a scope, together with the scope rows, to find
    the first item of each free scope: `DISTINCT ON` on PostgreSQL, `ROW_NUMBER() OVER (PARTITION BY scope …)` on SQL
    Server and MySQL. Then it locks those in due order until it has its count and one more. Its cost grows with the
    queue's due items.
  - **The look today.** Its scoped part sorts every waiting item in the same way. Its count of the waiting items and the
    age of the oldest due one, which the gauges report (S12), read the waiting index too, and S16A leaves them as they
    are: the look of the table above is mostly that count, and stays linear.
- **What the planner found** (4 December 2026). By hand, on the owner's machine while it ran other work: PostgreSQL
  15.20 and MySQL 8.4.13 in their shared containers, SQL Server 2019 in a container of its own. Each queue had 100,000
  waiting items, all due, with fresh statistics, in one of four shapes:
  - **A**, the owner's: 1,000 scopes of 100 items, interleaved in due order as the program writes them;
  - **B**: 100,000 scopes of one item;
  - **C**: one scope of 99,000 items due first, then 1,000 scopes of one item;
  - **D**: 1,000 scopes of 100 items, the items of each scope due in one block.

  One claim of one item, in ms; a claim of 20 took about the same where no second figure is given:

  | Form | Database | A | B | C | D |
  | --- | --- | --- | --- | --- | --- |
  | Today's | PostgreSQL | 61–66 | 110 | 75 | 57–63 |
  | Today's | SQL Server | 145–160 | 210–228 | 132–154 | 141–149 |
  | Today's | MySQL | 387–391 | 666–728 | 417–429 | 519 |
  | Skip scan | PostgreSQL | 15–18 | 530–590 | 16–17 | 16–21 |
  | Walk | PostgreSQL | 0.9 | 0.6–0.9 | 733–788 | 1.0; 18 for 20 |
  | Walk | SQL Server | 4 | 4 | 380–406; 470–551 for 20 | 4–8 |
  | Walk | MySQL | 3.6–4.9 | 4.4–5.1 | 513–563 | 3.6–14 |

  - **The skip scan** is the architect's seek per scope: a recursive statement that descends the new index once per
    scope to the first due item of each. It reads one entry per scope, so its cost grows with the queue's scopes instead
    of its items: below today's on A, C and D, five times today's on B.
  - **The walk** reads the waiting index in due order and stops at its count and one more, as the claim of a queue
    without scopes does. It passes over an item whose scope has a row, and over one that an earlier due item of its
    scope precedes; the new index answers that second check with one seek. Its cost grows with the items it passes
    over: few on A, B and D, and on C every item of the large scope, in the claim that takes that scope's first item.
  - **C with its large scope held,** as during a drain once that scope's first item is claimed: the walk passes the
    99,000 items with one seek of the scope row each. It took 25–37 ms on PostgreSQL, 255–390 ms on SQL Server and
    172–184 ms on MySQL, against today's 70–72, 145–149 and 310–320 ms.
  - **The look as a walk.** Its scoped part reads the waiting index in due order and stops at the first item whose
    scope has no row; it needs no new index. On A it took 0.05–0.3 ms on PostgreSQL, under 1 ms on SQL Server and
    0.4–5 ms on MySQL, against today's 36–49, 12–34 and 114–213 ms; with C's large scope held, 20, 194 and 203 ms, where
    today's took 134 ms on PostgreSQL. A skip scan of the look took 21–81 ms on MySQL. The count of the waiting items
    took 7–12 ms on PostgreSQL and 8–11 ms on MySQL, whatever the form.
  - **The plans.**
    - PostgreSQL locks after the filters by the statement's structure: the lateral's `FOR UPDATE SKIP LOCKED` sits
      above the filtered walk of the waiting index, and the row comparison with an earlier item is an index condition
      of the new index.
    - SQL Server placed the locking `CROSS APPLY` below the filters in the plain form, so it would lock items that it
      then leaves out. A `TOP` on the walk's derived table keeps the filters under the lock, as `SET SHOWPLAN_TEXT`
      showed.
    - MySQL evaluated the locking `EXISTS … FOR UPDATE SKIP LOCKED` last, after the two `NOT EXISTS` with
      `NO_SEMIJOIN`, and locked exactly the count and one more: two rows of `performance_schema.data_locks` for a claim
      of one.
    - A check of the first item written as `due.id = (SELECT … ORDER BY due_at, id LIMIT 1)` planned a sort per row on
      MySQL and ran more than 60 s on C. The `NOT EXISTS` of an earlier item, with `earlier.due_at <= due.due_at AND
      (earlier.due_at < due.due_at OR earlier.id < due.id)`, seeks; PostgreSQL's row comparison
      `(earlier.due_at, earlier.id) < (due.due_at, due.id)` does the same.
  - **PostgreSQL's 1,109.6 ms** was not reproduced. Today's claim took 60–130 ms by hand on the same backlog, with fresh
    statistics, with stale ones and after the program's 20 concurrent writers; S16's author had measured 132.3 ms, and
    162.1 ms in an earlier run. With JIT forced, today's claim took 660–760 ms and the walk 443 ms. The estimated cost
    over 100,000 items was 28,352 for today's claim and 66,715 for the walk; both grow with the backlog, and above
    `jit_above_cost`, 100,000 by default, PostgreSQL compiles the statement. JIT is the candidate cause, not a proven
    one.
  - **An artifact of the planner's harness,** not of the stores: a MySQL user variable compared with the `ascii_bin`
    column `queue` read no index, so the planner's runs used literals, as MySqlConnector sends the store's parameters.
- **The form: a walk in due order** (the owner, 5 December 2026, on question 1 of the planner).
  - **Why.** On the owner's shape the walk costs a few milliseconds on every provider, and it reads as the claim of a
    queue without scopes does, with two checks more. Its bad case, C, is many items of one scope due before the others,
    a burst of one scope. The skip scan's bad case, B, is many scopes of few items, the usual shape of a scope per
    customer.
  - **The limitation,** stated in `docs/storage.md` and nowhere built around: a scoped claim reads the waiting items in
    due order until it has its count and one more, so it reads each due item it passes over, of a held scope or behind
    an earlier due item of its scope. Where many items of one scope fall due before those of other scopes, a claim
    reads each of them, as C shows.
- **The index,** in the contract commit, listed under [Changes of the contract](#changes-of-the-contract) with the
  owner's rule of 1 December 2026.
  - PostgreSQL and SQL Server: `CREATE INDEX moltaro_work_item_scoped ON moltaro_work_item (queue, scope, due_at, id)
    WHERE state = 1 AND scope IS NOT NULL;`; on PostgreSQL `state < 2` instead, after review round 1.
  - MySQL: `INDEX moltaro_work_item_scoped (queue, state, scope, due_at, id)` in the item table, beginning with `queue`
    and `state` as its other indexes do. Without a partial index it holds every row, so every enqueue and every change
    of an item's state updates it.
  - **One operation.** It serves the claim's check that no earlier due item of the item's scope waits. Each script's
    comment and the sentence of `docs/storage.md` "Its indexes serve one operation each" say so; the MySQL section's
    paragraph on its indexes names it.
  - **Version 1, changed in place.** The schema is a draft until the first release, as the process's "Until the first
    release the public contract is a draft" says, and S3, S4B, S14 and S15 changed version 1 in the same way. A version
    2 would need the upgrade from version 1 that `docs/storage.md` plans "with the later version": a script and code for
    databases that no adopter has. A database created from version 1 before S16A lacks the index; its claims stay
    correct and can be slow. Nothing is built for it.
- **The claims,** in the implementation commit. Each keeps one command or one batch, the part of the held items whose
  lease ended, the scope rows inserted in the order of the scope, and what a claim takes and returns.
  - **PostgreSQL.** The CTEs `head` and `due` give way to the walk inside `waiting`; `lease_ended`, `candidate`,
    `taken`, `held_scope` and `claimed` stay.
  - **SQL Server.** `@due` and its `ROW_NUMBER` go. The walk is a derived table under a `TOP`, with the `CROSS APPLY …
    WITH (UPDLOCK, READPAST, FORCESEEK)` over it under `TOP (@count + 1 - @ended)`; the loop that inserts the scope rows
    with `IGNORE_DUP_KEY` stays.
  - **MySQL.** `ChooseScopedSql` and `LockChosenSql` become one `INSERT … SELECT` into `moltaro_work_step` that walks
    and locks, the locking `EXISTS` last, and whose rows carry the scope; `HoldScopesSql` and `ScopedTaken` stay.
  - **The look.** Each store's scoped part becomes the walk of the look above. What a queue declared without scopes
    counts, the count of the waiting items and the age of the oldest due one do not change.
  - **JIT.** Over 1,000,000 waiting items in each of the shapes A to D, PostgreSQL compiles neither the scoped claim nor
    the look with JIT. The means is the author's, within the operation's one command, and the pull request shows it
    with the plans. Before the implementation commit the author confirms or rules out JIT as the cause of the 1,109.6
    ms with a control, and reports it.
  - **Comments.** Each statement's comment says what it reads, why its lock comes after its filters, and the
    limitation. The comments that say a claim or a look "grows linearly" with the queue's items change with them.
- **The program,** in the implementation commit.
  - **What it measures.** As S16's: the median of ten scoped claims of 20 over the scoped backlog, and the two drains
    where that claim takes 100 ms or less. Each drain takes 20,000 items of its backlog of 100,000, the scoped one
    stopping at twice the unscoped one (the owner, 5 December 2026, on question 3 of the planner).
  - **Its outcome.** The rule's line says one of: "kept: a scoped claim within 100 ms and the scoped drain within twice
    the unscoped one"; "missed by the scoped claim", and the drains are not run; "missed by the scoped drain".
  - **Its bound.** S16's author measured MySQL's unscoped drain at about 6 items per second on the loaded machine: about
    an hour for 20,000 items, and more than four hours for 100,000, beyond the program's bound of two hours. The author
    runs each provider's drains once before the implementation commit. Where one cannot end within the bound, the
    author finds the cause by the process's rule on a measured fall and reports it before the coordinator's run.
- **Commits.**
  1. **Contract.** The index in the three scripts with their comments; in `docs/storage.md`, the sentence of the indexes
     and MySQL's paragraph on them; the entry under Changes of the contract. No statement of a store changes, and every
     test passes.
  2. **Tests.** The two cases of `RetriesConformance` fixed, as S16's brief recorded:
     - `A_handler_that_ignores_its_token_after_the_attempt_timeout_loses_the_item_to_the_next_claim` hangs when a
       statement fails before its `try`, because then nothing ends the handler, and the worker's dispose waits for it.
       Its `try` starts right after the worker starts; no assertion changes.
     - `An_item_that_keeps_failing_is_retried_after_a_doubling_backoff_and_is_dead_after_its_attempt_limit_with_its_text`
       fails when more than a second passes between the retry's write and the next look, because the database's clock
       runs on while the test's clock stands. Its two margins grow from 1 s to 5 s: a delay that did not double still
       fails, and `AttemptPolicyTests` holds the exact doubling.

     One new shared case, in `ScopesConformance`, beside the case of a held scope it mirrors:
     `A_free_scope_keeps_no_item_of_another_scope_from_being_claimed_even_when_more_of_its_items_than_a_batch_holds_are_due_earlier`.
     Six items of one scope are due, then one of another; a claim of 2 takes the first of the six and the other scope's
     item, and reports no more claimable. A walk that counts the later items of a scope it took, or that gives up after
     a number of reads, fails it. It passes at S16's head, so nothing is skipped.
  3. **Implementation.** The three stores and their comments; the paragraph of `docs/storage.md` on a scoped claim; the
     program.
- **What must not change,** and what shows it. No assertion changes but those of the two recorded cases.

  | Guarantee | Shown by |
  | --- | --- |
  | At most one item of a scope is held (rule 10) | `No_item_is_claimed_while_another_item_of_its_scope_is_held`, `Concurrent_claimers_never_hold_two_items_of_one_scope_at_once`, `Claimers_that_claim_and_complete_at_once_over_many_scopes_never_hold_two_items_of_one_scope_and_never_deadlock`, `A_batch_takes_at_most_one_item_per_scope_and_items_of_several_scopes_together`, `When_a_held_items_lease_ends_that_item_and_no_other_of_its_scope_is_claimed` |
  | A due item that a transaction locks holds back its scope (W7) | `A_due_item_locked_by_an_open_transaction_holds_back_its_scope_and_costs_no_statement_until_that_transaction_ends`; each provider's `A_scoped_claim_after_a_burst_that_the_statistics_predate_ends_within_a_second`, whose claim now passes all 5,000 items |
  | Of two claims that race for a free scope, the second leaves its item out without a unique violation, and keeps no item beyond its count and one more locked | `A_claim_whose_scope_row_another_transaction_inserts_first_waits_for_it_and_leaves_its_item_out_only_if_it_committed`, `A_claim_of_one_that_loses_the_race_for_its_scope_takes_nothing_and_reports_no_more_claimable`, `A_scoped_claim_that_waits_for_a_scope_row_keeps_no_item_beyond_its_count_and_one_more_locked`, and SQL Server's and MySQL's `A_large_scoped_claim_that_waits_for_a_scope_row_keeps_no_item_beyond_its_count_and_one_more_locked` |
  | More claimable, exactly | `A_claim_that_leaves_only_items_of_a_held_scope_or_of_a_scope_it_took_reports_no_more_claimable`, `A_claim_that_leaves_an_item_of_a_free_scope_reports_more_claimable`, `A_held_scope_keeps_no_item_of_another_scope_from_being_claimed_even_when_more_of_its_items_than_a_batch_holds_are_due_earlier`, `An_item_waiting_for_a_retry_lets_the_next_item_of_its_scope_be_claimed_first`, `Items_without_a_scope_are_not_serialized`, the new case |
  | The next claimable time | `The_next_claimable_time_leaves_out_a_waiting_item_whose_scope_is_held`, `The_next_claimable_time_of_a_queue_declared_without_scopes_counts_a_waiting_item_that_carries_a_scope`, `An_item_of_another_scope_that_falls_due_while_a_held_scopes_item_waits_starts_at_its_due_time`; each provider's `A_look_at_a_scoped_queue_behind_many_held_scopes_that_the_statistics_predate_ends_within_a_second` |
  | The exact counts: one statement for the scoped claim of a batch and for each write that ends a hold, none for an item behind a held scope | `A_scoped_claim_of_a_batch_costs_one_statement_and_each_write_that_ends_a_hold_one`, `An_item_waiting_behind_a_held_scope_costs_no_statement`, `After_a_completion_the_next_item_of_the_scope_starts_without_waiting_for_an_idle_bound`, `A_completion_during_a_stop_hands_the_next_item_of_its_scope_on_to_another_worker`, the cases of W16 |
  | The database's clock decides (rule 12) | The review of the SQL: every due time is compared with the database's now, as today: `statement_timestamp()`, the batch's `@now` and `UTC_TIMESTAMP(6)` |

- **Acceptance.**
  - From `src`, `dotnet build`, `dotnet test` on the three databases and `dotnet format --verify-no-changes` pass. The
    samples run.
  - Every conformance case passes on PostgreSQL, SQL Server and MySQL in CI, with its exact counts, and so do the cases
    of each provider's project, `StaleStatisticsTests` among them.
  - **The plans.** The pull request shows, per provider, the plans of the scoped claim and of the look on A, with the
    lock above the filters, and the hand timings of both on A to D before and after, as the planner's table gives
    them; for PostgreSQL also the plans over 1,000,000 items, without JIT.
  - **The figures.** The coordinator runs the program on a machine that runs nothing else. On each provider the scoped
    claim's median is at most 100 ms and the scoped drain at most twice the unscoped one (the owner, 5 December 2026,
    on questions 2 and 3).
  - **A miss** follows the process's rule on a measured fall: the cause, with a control or a profile; the comparison
    with established systems; the alternatives, among them the skip scan on that provider, each kept only with a
    number. The owner is asked only when nothing helped and the target is missed.
  - **`README.md`.** The coordinator records "Performance" from that one run: the column of the scoped claim, every
    other figure of the table, because the index changes the enqueue rates and the table names one run, and the line
    of the machine. The words on a scoped claim say what it reads, instead of "an index that keeps it small is
    planned". The owner's rule on `README.md` of 4 December 2026 holds.
  - **`docs/storage.md`.** Its paragraph on a scoped claim no longer says that the claim and the look read every due
    item. It states the limitation, says that the look's count still grows with the waiting items, and names what the
    program measures.
  - **The explanations.** The planner found that E1 and E2 say nothing of what a scoped claim reads, so neither changes;
    a sentence that S16A makes untrue changes in both forms.
- **Breaker's targets, in order.**
  1. **At most one holder per scope.** Concurrent claimers of 1, 20 and hundreds over many scopes, with items without a
     scope, completions, retries, releases, leases that end and reclaims, marks and revivals: never two items of a scope
     held, never a deadlock, never a unique violation.
  2. **The first item.** A head that a caller's transaction locks, at READ COMMITTED and at REPEATABLE READ, holds back
     its scope; a head that a concurrent claim takes leaves its scope's next item out of the other claim; items of one
     scope with the same due time go in the order of `id`; an item waiting for a retry lets the next one go first.
  3. **What a claim locks.** Only the items it takes and one more, never an item of a held scope or a later item of a
     free one, at counts of 1, 20 and hundreds, after stale statistics and, on SQL Server, under a plan cached for a
     small queue; seen in `pg_locks`, `sys.dm_tran_locks` and `performance_schema.data_locks`.
  4. **More claimable and the next claimable time,** exactly: behind held scopes, locked heads and items without a
     scope, in a queue declared without scopes, and with W7 in the look.
  5. **The fence.** A write with a reclaimed fence leaves the scope row of the current holder, and a write that ends a
     hold hands the scope to its next item.
  6. **One command per operation and the database's clock,** in every changed statement.
- **To read.** S16's brief, "The index of scoped queues"; the briefs of S11 on scopes, of S14 on the scoped claim's lock
  in order and of S15 on MySQL's claim; `docs/storage.md`, "The provider contract" and the section of each database;
  each provider's `StaleStatisticsTests`; `Moltaro.Work.Measurements/ProviderMeasurement.cs`.
- **Out of scope.**
  - A head of each scope kept by the writes.
  - Any other change of the schema. One that a number shows the walk needs, such as the scope in the waiting index, is
    the coordinator's to take, listed as this index is.
  - The claim and the look of a queue without scopes.
  - SQL Server's table variables other than `@due`, which the walk makes needless; the owner planned them after the
    first release (4 December 2026).
  - Tests gated on times.
  - Any change of the core.
- **After review round 1,** the coordinator's decisions of 5 December 2026. The breaker found no failure. The
  reviewer found that the check of an earlier item of the scope does not seek on two providers.
  - **PostgreSQL's scoped index is partial on `state < 2 AND scope IS NOT NULL`,** and the claim's check reads
    `earlier.state < 2`.
    - **Why.** With statistics taken while the queue was small, PostgreSQL served the check from the waiting index,
      whose predicate `state = 1` the check implied, and so read every waiting entry of the queue before each item. A
      claim of 10 over a burst of 5,000 items in 20 scopes, each scope's items due in one block, took 2.1 s, against
      18.5 ms for S16's claim; a claim of 300 over 100,000 items in blocks took 96.7 s. The committed case did not show
      it, because its interleaved items meet an earlier item of their scope within about 20 entries.
    - **The form.** A predicate that the check implies and the waiting index's does not leaves the scoped index as the
      only one for the check: the same claim took 57 ms. `CHECK (state BETWEEN 1 AND 4)` makes `state < 2` mean
      waiting. SQL Server keeps `state = 1`, because its check forces the scoped index.
    - **The case.** Each provider's `StaleStatisticsTests` gains a scoped claim of 20 after a burst that the statistics
      predate, of 5,000 items in 20 scopes whose items are due in blocks, bounded as the other cases are.
  - **MySQL's check compares an item with the first waiting item of its scope:** `due.id = (SELECT first.id … FORCE
    INDEX (moltaro_work_item_scoped) … ORDER BY first.queue, first.state, first.scope, first.due_at, first.id LIMIT 1)`.
    - **Why.** The `NOT EXISTS` of an earlier item is a lookup on `(queue, state, scope)` with `due_at` and `id` as a
      filter. So for the first item of a scope, which the claim takes, it read every waiting entry of the scope, due or
      not: 99,004 entries and 65–106 ms for a claim of 1 where one due item led 98,999 later items of its scope, and
      2,160 entries for a claim of 20 on A. The stated limitation does not cover this, because no due item is passed
      over.
    - **The form.** Ordered by the whole prefix of the forced index, the subquery reads one entry and does not sort: 1
      entry and 2.4 ms on that backlog, and 20 entries for a claim of 20 on A, with the claim still locking its count
      and one more. The planner's finding that `due.id = (SELECT … ORDER BY due_at, id LIMIT 1)` sorts per row holds
      for that order only.
  - **The sentences.** With both forms, the check is one seek on every provider, as the scripts' comments and
    `docs/storage.md` say. MySQL's comment on the form with `LIMIT` changes with it, and PostgreSQL's comment says
    that a row which another transaction changed after the claim's snapshot stays locked once the recheck refuses it.
  - **Left as it is.** The look's estimated cost passes PostgreSQL's `jit_above_cost` at about 1,400,000 waiting items,
    beyond the bound of the brief. Nothing is built for it.
- **The outcome** (5 December 2026).
  - **Review round 2** found nothing that blocks. Its two P4s are fixed:
    - the block case of each provider's `StaleStatisticsTests` has 10,000 items, so that the old form fails it by a wide
      margin; MySQL's has 5,000, because its forced index rules out that plan;
    - the held-scopes case bounds a claim as well as a look.
  - **The breaker** found no failure. Rerun at the fixes, its lock probe on SQL Server now and then saw an `OBJECT X`
    lock of subtype `UPDSTATS` on the item table: SQL Server's own statistics update inside the claim. It covers no
    row, blocks no claim, enqueue or look, and occurs as well before this sprint, so nothing changes.
  - **The coordinator's run** on a machine that ran nothing else: PostgreSQL, SQL Server and MySQL each keep the rule's
    thresholds.

    | Figure | PostgreSQL | SQL Server | MySQL |
    | --- | --- | --- | --- |
    | One scoped claim of 20, the median of 10 | 4.3 ms | 10.7 ms | 10.7 ms |
    | The drain of 20,000 items without a scope | 81.5 s | 170.5 s | 227.4 s |
    | The drain of 20,000 scoped items | 103.8 s | 193.7 s | 234.4 s |

    `README.md` records every figure of that run in "Performance".

### S18 · The release of 0.1.0

**Track:** light · **Branch:** `chore/release-0.1.0` · **Author:** Opus 5.5, `xhigh`, an agent with no other role in
the epic, because the sprint touches about forty files, every default, range and log line of the guide has to match the
code, and the release job first runs on the release tag · **Review:** an independent reviewer and the technical writer,
both `xhigh`, in rounds as for code; no breaker · **Needs:** S16A.

- **Goal.** Everything the owner needs to tag `v0.1.0`, as [branches and releases](branches.md#releases) says: the
  documentation that a team and a developer meet, the packages as nuget.org shows them, the release automated, and this
  document removed, every rule it holds kept in a home of its own. Nothing the library does changes.
- **The technical writer,** by the owner's decision of 5 December 2026, which the same day made it a role of the
  [development process](process.md#review); the role's text in `process.md` is a change of this sprint. Its first pass
  read the whole documentation on `main` at `49d7bba`, with the repository's front page and the package metadata. Its
  report numbers 25 findings, cited below as F1 to F25; the coordinator hands it to the author, the reviewer and the
  writer with this brief. Its second pass reads the sprint's head beside the independent reviewer, against this brief.
- **The owner's decisions of 5 December 2026** on the findings of the writer's first pass, which needed
  the owner:
  1. **Configuration and operation** get a product document of their own, `docs/guide.md`: the options
     and their defaults, the handler's rules, the log lines, the metrics, a checklist per database and
     the full list of limitations. `README.md` stays the front page: what the library is and why, how
     mature it is, the install, the quick start, the shapes, the samples, a short list of limitations
     that links the guide, and the figures. The metrics move to the guide. The layout of `AGENTS.md`
     names the new document.
  2. **GitHub Pages** serves `docs` from `main`, so that a visitor opens the animated explanations.
     S18 adds `docs/.nojekyll`; `README.md` and the Markdown explanations link the served pages; the
     links of the HTML explanations to the concept and to `docs/storage.md` go to github.com. The
     coordinator turns the setting on once S18 is merged.
  3. **The comparison** of the concept's section 8 states facts about this library, not verdicts on
     others, and `README.md` links it in one line.
  4. **How the repository and the packages are found.** The coordinator sets the repository's About,
     its topics, its website and turns its wiki off once S18 is merged. About: "Durable background work
     for .NET in your own PostgreSQL, SQL Server or MySQL database: enqueue in your transaction,
     coalesce per key, leases with fencing, retries and dead items, retention, no polling loop." Topics:
     `dotnet`, `csharp`, `background-jobs`, `job-queue`, `work-queue`, `postgresql`, `sql-server`,
     `mysql`. Website: the core's page on nuget.org once it is published. In S18: the packages' tags
     (`background-jobs`, `job-queue`, `work-queue` for all, and each provider its database), shorter
     descriptions, and the hosting package's description corrected.
  5. **Releases are automated, as in Moltaro.OnecOutpost.** A tag pushed from `main` publishes the
     packages to nuget.org and then creates the GitHub Release of the tag, from `publish.yml`, with
     `contents: write` only where the Release is created. Its notes link the packages on nuget.org and
     the documentation at the tag, not a list of pull requests. An agent creates a release tag when
     the owner tells it to, for that version. The coordinator created the nuget.org Trusted Publishing
     policy `Moltaro.Work` the same day, at the owner's request: repository `andrton/Moltaro.Work`,
     workflow `publish.yml`, the packages `Moltaro.Work` and `Moltaro.Work.*`. It is active.
     The README of the packages is focused and technical and leads to GitHub; the writer's second pass
     reviews it by name.
  6. **The process stays public as it is.** `docs/work/README.md` opens by saying that it holds the
     maintainers' working documents and that nothing in it is needed to use the library; the link of
     `README.md` to `AGENTS.md` reads "Contributing: how the project is built and reviewed".
- **Where the parts of this document go.**

  | Part | Home after S18 |
  | --- | --- |
  | Status, Standing permission, Requirements, Acceptance, Changes of the contract, Order, the Status table, Stage 1's rules for every public member, the briefs S1 to S16A | Nowhere: Git history and the pull requests keep them. What they decided is in the code and its XML documentation, which states Stage 1's rules on each member, in the schema scripts and in `docs/storage.md`. The checks of the Acceptance that still apply are this brief's |
  | Goal; Scope, "Included" | `README.md`, "Status" |
  | Scope, "Left out" | Concept §7 for the non-goals; the guide's limitations for the five left out because nothing needed them |
  | The study | Nowhere: no code was adapted from a source, so `THIRD-PARTY-NOTICES.md` stays as it is |
  | Open questions, PQ1 to PQ8; Where the concept is silent, W1 to W16 | The homes of the table of labels below |
  | Rules and their tests | Concept §9 (F7): one row per rule of §3 with the test classes that hold it, those of `Moltaro.Work.Tests/Policy` where .NET decides and the conformance areas where SQL decides, and the review of the SQL for rule 12; no sprint and no label |
  | Rules for every sprint | `process.md`, `branches.md`, `AGENTS.md` and the comment of `ConformanceDatabase` hold them; the table of samples goes to `README.md` (F19) |
  | The figures and findings of S16 and S16A | `README.md`, "Performance", and `docs/storage.md` hold what a reader needs |

- **The labels.** Comments cite this document's labels: 233 citations in 34 files, counted with the first grep below.
  112 are in 11 files of the libraries, 97 of W and Q and 15 of PQ. 119 are in 21 files of the tests, the test support,
  the samples and the measurement program: 98 of W and Q, 17 of PQ and 4 of sprints (`S9`, `S12`) in
  `RetentionConformance`. 2 are `PQ5` in the comments of `ci.yml` and `publish.yml`. Every one is in a comment: no XML
  documentation, SQL script or product document cites a label. Each rule cited already has a home:

  | Label | Rule | Home |
  | --- | --- | --- |
  | W2 | Keys of logs and runs, `KeyActive` | Concept §3, "Shapes"; the table of operations of `docs/storage.md` |
  | W3, PQ1, PQ8 | Coalescing: due time and backoff, the mark, revival, the scope of the first enqueue | Concept §3, "Shapes"; `WorkShapeEnum.Coalescing`; the table of operations |
  | PQ2 | A log item is deleted after success | Concept §3, "Shapes" |
  | PQ4 | No read API; an application reads the tables | `docs/storage.md`, "Reading the tables" |
  | PQ5 | The connection strings of CI | `exceptions.md`, X1 |
  | W6 | A wait's deadline from durations, on the client's clock | The constructor of `WorkClient`; `WorkNextDue` |
  | W7, W16, Q2, Q10 | Waiting: lease ends, a locked due item, deletes, handing on, a held scope, the look under a backlog | The remarks of `WorkWorker.RunAsync`; `docs/storage.md`, "What waiting costs" and its paragraph on `GetNextDueAsync`; `WorkNextDue` |
  | W8 | Requeue | `WorkClient.RequeueAsync`; the table of operations |
  | W9, PQ7 | The stop, and a release that gives the attempt back | The remarks of `RunAsync`; `IWorkStore.ReleaseAsync`; the table of operations |
  | W10 | Errors of an enqueue | `docs/storage.md`, "Errors"; `WorkTransaction.EnqueueAsync` |
  | W11 | The signal's group and key | The remarks of `WorkQueue` |
  | W12, Q5 | The worker's own failures, and which exception ends its run | `WorkWorker.Failed` and `RunAsync` |
  | W13 | Handler outcomes and the reason kept | `IWorkHandler`; `docs/storage.md`, "Limits that the schema fixes" |
  | Q4 | A cancellation that the driver reports as its own error | `docs/storage.md`, "Cancellation" and the sections of SQL Server and MySQL; the remarks of their stores |

  W1, W4, W5, W14 and W15 are cited nowhere; `docs/storage.md`, `WorkTransaction.EnqueueAsync` and
  `WorkWorkerOptions.Lanes` hold them. A home that turns out not to hold the rule a comment cites is reported to the
  coordinator, not written by the author.
  - **The sweep.** A citation goes. Where a comment without it no longer says which rule it follows, a head comment
    that lists the rules its file holds or a sentence that reads only through the label ("as W6 requires"), it names
    the home instead, in words such as "the remarks of `WorkWorker.RunAsync`". No rule is restated, and nothing else of
    a comment changes. A comment names no sprint and no breaker's probe: "The breaker's S9 of S12" and its like go,
    and what the case shows stays. The two workflows cite exception X1, as their other comment does.
  - **Done** when both come back empty, from the repository's root; `docs/work` keeps its own entries and records:

    ```bash
    git grep -nE '\b(PQ|Q|W)[0-9]+[a-z]?\b|\bS[0-9]+[A-Z]?\b|Epic 1 plan' -- . ':!docs/work'
    ```

    ```bash
    git grep -n 'epic-1-first-release'
    ```
- **Acceptance.** The owner's rule on `README.md` of 4 December 2026 holds for every text a reader meets: short
  paragraphs or lists, no epic, stage, sprint or process.
  - **The front page, `README.md`** (decisions 1, 3 and 6; F1, F3, F5, F6, F12, F14, F19, F21, F22, F23).
    - It opens with what the library is and why, in plain words, and half a sentence on Moltaro.Signals, as F3 says.
    - "Status", which `AGENTS.md` names, says: 0.1.0, the first release; versions stay 0.x until a first production
      adopter, so the API may change (D14); what works, on .NET 10 and the three databases; and in one sentence how it
      is tested, as F6 says. Nothing in it is untrue once the tag is pushed: nothing says that a release is planned or
      that nothing is published.
    - The install, with the `dotnet add package` lines F1 names, and the quick start come before the shapes. The quick
      start's first registration snippet has its `using` lines, and it links the guide's checklist of its database.
    - Waking is described as F12 says; a scope of the container is "a service scope", here and in sample 04 (F21).
    - The shapes keep their diagrams, the table side by side and "Which one to choose"; their bullets move to the
      explanation of the shapes (F22).
    - "Samples": a table of each folder and what it shows, from this document's table of samples (F19).
    - "Performance": headers in a reader's words, one value per cell, drains as items per second, and more workers
      "not measured" (F14). The figures are the run of 5 December 2026, as they are or by arithmetic the text states.
    - A short list of limitations, a line each, that links the guide's full list (decision 1, F5); one line that
      links the comparison of concept §8 (decision 3).
    - "Packages" says that a provider brings the core and what a process with and without a generic host adds (F1),
      and links each package's page on nuget.org. "Deployment" and "Metrics" move to the guide.
    - "Documentation" links the guide, each explanation in Markdown and as its page served by GitHub Pages, and
      `AGENTS.md` in decision 6's words.
  - **The guide, `docs/guide.md`** (decision 1; F4, F5, F8, F9, F13, F17), for a developer who adopted the library:
    - the options of `WorkQueueOptions` and `WorkWorkerOptions` in two tables, each default and range as the code has
      it, the handler's rules and the caveat of `WorkQueue` (F4);
    - the log lines of `AddWorkWorker` as the remarks of `WorkServiceCollectionExtensions` give them, and what an
      application without the hosting package does instead (F13);
    - the metrics and deployment, moved from `README.md`, deployment with the sentence on identical replicas (F17);
    - per database, a checklist "Before you start": version, setting, rights, how the schema is applied, how the store
      is created over the driver's data source, and that a worker refuses a database whose check fails (F8, F9);
    - the full list of limitations, a line each with a link to where it is explained: those F5 names and the five that
      Scope left out because nothing needed them.
  - **The concept, storage, the explanations and the index** (decisions 2 and 3; F7, F18, F22, F23, F24).
    - The concept: its status line names no plan and no question, and §7 dates no decision (F24); §8 states how this
      library differs from each tool, facts about it and no verdict on the others (F23); §9 gains the table of rules
      and tests (F7). No guarantee and no decision changes.
    - `docs/storage.md` loses "What exists" (F24).
    - Each explanation, in both forms, has no status line of history and keeps which tests hold its steps (F24). A
      Markdown explanation links its served page, `https://andrton.github.io/Moltaro.Work/explanations/<name>.html`. An
      HTML explanation links another HTML explanation relatively and everything else on github.com, on `main`, its own
      Markdown form included, because Pages serves Markdown as plain text. `docs/.nojekyll` exists (decision 2, F2).
    - What `README.md` drops of the shapes is in `shapes.md` and `shapes.html` alike, and S16's rule of agreement holds:
      the Markdown steps and "All steps as text" compare equal without their tags, and the diagrams do not change.
    - `docs/README.md` opens with a reading order, the guide in it, and leaves to `AGENTS.md` the rules it states (F18).
  - **The packages** (decisions 4 and 5; F10, F11; Q9).
    - `src/PackageReadme.md` holds what F10 lists and nothing it excludes, but it names no version, because every later
      version carries the same file and nuget.org shows the version. `Directory.Build.props` (`PackageReadmeFile`) and
      `Directory.Build.targets` pack it in every package, and no package carries the repository's README.
    - Every package has the tags `background-jobs`, `job-queue` and `work-queue`; a provider adds `postgresql`,
      `sqlserver` or `mysql`. Each description is at most two plain sentences; the hosting package's says what F11
      proposes.
    - `<Version>` in `src/Directory.Build.props` is `0.1.1-dev`.
    - **Code a reader meets stays compiled.** Every code block of `README.md`, `docs/guide.md` and
      `src/PackageReadme.md` is a copy of compiled code, shortened by leaving lines out, a value at most replaced by a
      name: of a sample, or, for the stores of SQL Server and MySQL, of each provider's test
      `A_store_over_a_…_data_source_is_created_without_opening_a_connection`. The reviewer compares each block with its
      source. "Samples and README code" of `AGENTS.md` names the guide and the package README too. Nothing is built
      for it.
  - **The release** (decision 5; F16). In `publish.yml`, a job of its own creates the GitHub Release of the tag, after
    the job that pushes the packages and only when that job passed.
    - `contents: write` is granted to that job alone, which has no `id-token`. The job that pushes keeps
      `contents: read` and `id-token: write`.
    - The Release is regular, neither a draft nor a pre-release, and verifies its tag, as Moltaro.OnecOutpost's
      `publish.yml` does with `gh release create --verify-tag`.
    - Its notes, written from the tag by one step: the version, a link to each of the five packages on nuget.org at
      that version, and `README.md` and the guide at the tag; no list of pull requests.
    - `branches.md`, "Releases", says that Publish then creates the Release, and its setup of Trusted Publishing agrees
      with the policy that decision 5 records.
    - **Checked before a tag exists:** the reviewer reads the workflow against these points, runs the commands of the
      notes step locally with `GITHUB_REF_NAME=v0.1.0` and the other variables they read, and reads the notes printed.
  - **Samples and XML documentation** (F19, F20). `Program.cs` loses its stale sentence on samples that stop, and sample
    05 gains its line on coalescing and logs (F19). `WorkTransaction.EnqueueAsync` documents no provider that "does not
    implement the enqueue yet", and its comment names no sprint (F20); no other XML documentation changes.
  - **The working documents** (decision 6; F25).
    - `docs/work/README.md` opens as decision 6 says, names no epic in progress and no project still to be created, and
      links no epic document.
    - `open-questions.md`: every answered entry that says where its rule lives names its home: that of the table of
      labels, the XML documentation of `WorkClient` (Q6) and of `AddWorkWorker` (Q8), or `src/PackageReadme.md` (Q9).
      A question keeps its words, without its link to this document.
    - `AGENTS.md`: "Layout" names `docs/guide.md`; its sentence on the names that "the plan of the first epic" fixes
      points to no document; its lists of the documents that a change of behavior and the end of a larger block of
      work bring up to date name the guide, and so does step 7 of `process.md`.
    - `exceptions.md` stays as it is: "PQ5 of the Epic 1 plan" in X1 records an approval, which Git history keeps.
    - This document is removed.
  - **The documents against the code.** The author compares `README.md`, the guide, the concept, `docs/storage.md` and
    the explanations with what exists, as `AGENTS.md` asks at the end of a larger block of work. A disagreement with an
    accepted decision is reported, not edited.
  - **Checks.**
    - From `src`, `dotnet build`, `dotnet test` on the three databases and `dotnet format --verify-no-changes` pass. The
      samples run to the end.
    - `dotnet pack -c Release` from `src` produces exactly the five packages, each with `src/PackageReadme.md` as its
      readme and its tags and description in its nuspec.
    - No entry point throws `NotSupportedException`, and no test is skipped.
    - The two greps of the labels come back empty.
    - Every relative link and anchor of `README.md`, `docs/*.md` and the Markdown explanations resolves; every link of
      `src/PackageReadme.md` is absolute; every link to a served page names a file under `docs`.
- **Order and commits.** Light track, so no commits of contract, tests and implementation. One commit per area, the
  build green after each, in this order, because the package README links the headings of `README.md` and the sweep
  looks each label up here:
  1. the front page and the guide, with `docs/.nojekyll`, `docs/README.md`, `AGENTS.md`, `process.md` and the samples;
  2. the concept, `docs/storage.md` and the explanations;
  3. the packages;
  4. the release: `publish.yml` and `branches.md`;
  5. the labels, with F20;
  6. the working documents and the removal of this document.

  The fixes of each review round follow, a commit each.
- **At the close and after the merge,** the coordinator reports to the owner that no question is open. After the merge
  it does what decisions 2, 4 and 5 give it, the tag on the owner's word, and then checks that both jobs of the tag's
  Publish run passed, that the Release has its notes, that the five packages show this README on nuget.org, and that the
  served pages open with their links. A failed job goes to the owner, and a tag never moves.
- **To read.** `AGENTS.md`; [Review](process.md#review) and [Releases](branches.md#releases); `README.md`, the concept,
  `docs/storage.md` and the explanations as they stand; the writer's report; this document as a whole, for the sweep and
  the table of samples; the [open questions](open-questions.md); the remarks of `WorkQueueOptions`, `WorkWorkerOptions`,
  `WorkMetrics` and `WorkServiceCollectionExtensions`, for the guide; the step of Moltaro.OnecOutpost's `publish.yml`
  that creates its Release.
- **Out of scope.**
  - Any change of behavior, of the public API or of a guarantee.
  - New measurements: the figures stay those of 5 December 2026.
  - SQL Server's enqueue without its table variable, planned after the first release (the owner, 4 December 2026).
  - A CI badge, a package icon and release notes inside the packages, which F6 and F11 leave to the owner and no
    decision takes.
  - The settings of the repository, which are the coordinator's after the merge.
