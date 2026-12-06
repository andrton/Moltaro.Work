# Epic 2: Defer and the report of dead items

**Status:** approved by the owner on 5 December 2026, with the contracts of all four sprints, after
two rounds of the plan's independent review. The owner's answers to its questions are under
[decisions](#decisions-of-the-owner).

**Standing permission:** given by the owner on 5 December 2026, as in Epic 1
([branches and releases](branches.md#who-does-what), "Who does what"). Version 0.1.0 is released,
so a change of the public contract that this plan does not write out waits for the owner
([process](process.md#the-plan)); a sprint that finds one stops and asks. For the night of 5 to 6
December 2026 the owner let the coordinator decide such a question by its recommendation when every
guarantee is kept, and report it the next morning; one that weakens a guarantee stops the release.

## Goal

Version 0.2.0 of every package, with two features that the first adopter asked for, in general
terms: a handler can **defer** its item without spending an attempt, and the application is told,
at least once, of **every item that becomes dead**, also of one given up without its handler.

## Scope

**Included:** R1–R8, samples `12-Defer` and `13-DeadItems`, schema version 2 with its upgrade, and
the release of 0.2.0.

**Left out:** the 0.1.1 patch, released on its own before S1 merges; completing an item in the
handler's transaction and batch enqueue; any change of the idle look; a limit or a reason for a
defer; a backoff or a metric for reports; a read API; the outcome `Dead` of a revived item.

## Requirements

| # | Requirement | Level | Today |
| --- | --- | --- | --- |
| R1 | A handler result `Defer(delay)`. It makes the item due again `delay` after the database's now and gives the attempt back: no reason is stored and no backoff applies. The write is fenced (rule 5); the lease and the scope's hold end with it (rule 10). Each shape's rule holds while the item waits. Deferring has no limit | Must | No |
| R2 | A counter of deferrals per queue, apart from retries, listed in `README.md` | Must | No |
| R3 | Every item that becomes dead is reported to the application's code for its queue, with the item (queue, id, key, scope, payload, attempt) and its reason. This covers the handler's give-up, the attempt limit, and the claim beyond the limit after a lost lease | Must | No: only `AttemptEnded`, in memory, which hosting does not expose |
| R4 | At least once: a dead item is reported until the report succeeds, the item is requeued or revived first, or retention deletes it. This holds across a crash and a report that throws. A requeue is not affected; an item requeued and dead again is reported again | Must | No |
| R5 | The report reaches an application with hosting (`AddWorkWorker`) and one without it | Must | No |
| R6 | No statement while idle (principle 5). What reports cost is stated in `docs/storage.md` | Must | — |
| R7 | Schema version 2 on all three databases. `ApplySchemaAsync` brings a version-1 database up; a migration tool gets the script of each step; a 0.2 worker refuses version 1, saying how to upgrade | Must | No |
| R8 | The guide documents `Defer`, with the example of a build that waits for an apply, and the report, with the example of a run record. README's Status names both. The section of 0.2.0 in `CHANGELOG.md`. 0.2.0 on nuget.org | Release | No |

## Acceptance

The adopter's acceptance is the floor. Here it is in the library's terms, with where each part is
proven:

| Behavior | Proven by |
| --- | --- |
| A defer at any attempt writes a defer, never a give-up, also once the stop began. The worker's next claimable time is the defer's due time | `Policy` tests on a fake clock (S1) |
| A deferred item is not claimable before its due time and is claimable after it; its attempt number is unchanged; a defer by a holder whose lease was reclaimed is refused; its scope is free while it waits | Conformance on PostgreSQL, SQL Server and MySQL (S1). Where SQL decides, the conformance suite proves it, not the pure component (AGENTS.md, "Tests And Samples") |
| A worker dies on an item's last attempt. After the lease ends, the item is dead at the next claim without its handler, and the report runs once with the reason `Attempt n is beyond the attempt limit of m: the lease of the attempt before it ended without an outcome.` | Conformance on all three (S3) |
| A report that throws runs again, until it succeeds | Conformance on all three (S3) |
| A handler's `GiveUp` reaches the report with the handler's reason | Conformance on all three (S3) |
| The guide documents `Defer` and the report through `AddWorkWorker`, with the examples; README lists `moltaro.work.deferrals` | S1, S3, read again in S4 |
| The coordinator tags `v0.2.0` on the owner's word for that version, and the packages are on nuget.org | S4 |

## The architect's review of Epic 1, Stage 5

The review is at `5622568`. Both entries are joined to S1, as its first two commits (S1, "First"):
entry 1, the retry's delay computed twice, because the defer's due time must reach the wait too and
would otherwise be a third copy; entry 2, the switches of `WorkAttempt.RunAsync`, because S1 adds a
case to each. No refactoring sprint follows Stage 5.

**Answers to its questions:**
- *Does a defer survive a coalescing enqueue?* The shapes row holds as written (S1, case 6): the
  adopter's "as it does today"; no column marks a deferral.
- *A bound on deferrals?* No: a deferring item stays one row with its attempts unchanged.
- *Does an item revived at its give-up count as dead?* No, and it gets no report (S3); its
  `AttemptEnded` still says `Dead`, as documented.
- *Should `GiveUpAsync` return dead, revived or refused?* No: the pending report in the database
  decides; after a revived give-up the worker's take finds nothing, one statement on a rare path.
- *Does at least once need state in the schema?* Yes: schema version 2 (Q3).

## Decisions of the owner

Taken on 5 December 2026, each as the plan recommended (A):

- **Q1.** The report is a default member, `IWorkHandler.HandleDeadAsync`, which `AddWorkWorker`
  forwards; no new registration. So a worker whose handler lacks its own, such as a process of the
  previous build during a rollout, completes reports with the default: those items are reported to
  nothing (S3, limitations).
- **Q2.** Retention deletes a dead item whether its report succeeded or not; this narrows the
  adopter's "until the callback returns successfully", as R4 is worded.
- **Q3.** `ApplySchemaAsync` applies each missing step, and `GetSchemaScript(version)` gives each to a
  migration tool; D11 is widened. Why: at least once needs schema version 2 (Q4), and an application
  without a migration tool reaches it by deploying 0.2, as it created version 1 by deploying 0.1.
- **Q4.** The pending report lives in a new table, `moltaro_work_report`.
- **Q5.** A failing report is raised through `WorkWorker.Failed`, with a new property `Item`; hosting
  writes the Warning `FailedReport`.

D11 widened (S2) and D17, "a dead item is reported through its queue's handler, at least once, from
a table of pending reports" (S3), are decided. There are no open questions.

## Sprints

### Rules for every sprint

- **The process.** The [development process](process.md) applies. On the full track: the contract
  commit, then the tests, then the implementation. A reviewer, a breaker and a technical writer work
  beside the implementer, all at `xhigh`.
- **Branches.** `epic-2/sprint-<nn>-<name>`, and `chore/release-0.2.0` for S4.
- **Models and effort.** Every agent is Opus 5.5 (`claude-opus-5-5`), at the effort of
  [Models and effort](process.md#models-and-effort).
- **To read, for every sprint,** as on `main` when it starts: `AGENTS.md`, the concept, the
  [development process](process.md), [branches and releases](branches.md), `docs/storage.md`,
  `docs/guide.md`, and this plan with the owner's decisions of 5 December 2026.
- **Tests,** as in Epic 1: xUnit.net v3 with `FakeTimeProvider`; never a sleep; a behavior not
  implemented yet skipped with `SkipReason` of `Moltaro.Work.TestSupport`; a provider's test project
  fails, never skips, without its database (`MOLTARO_WORK_POSTGRESQL`, `_SQLSERVER`, `_MYSQL`); the
  database's clock moved with `ConformanceDatabase.MoveClockAsync`; a new conformance class abstract
  in `Moltaro.Work.TestSupport/Conformance` and derived in each provider's test project.
- **Samples.** Each sample has a numbered folder and runs to the end with `dotnet run`, on
  PostgreSQL through `MOLTARO_WORK_POSTGRESQL`. In the contract commit it reports where it stops:
  `Stops here: <what> is not implemented yet.`. The owner judges the contract by the samples.

### Order

```text
S1 defer ── S2 schema version 2 ── S3 the report of dead items ── architect's review (S3R if taken) ── S4 release 0.2.0
```

The schema goes before the report, whose give-up writes into the new table; each one's races are
reviewed alone. The architect's review comes before the release, so that a refactoring lands in 0.2.0.

### Status

| Sprint | Result | Track | Status |
| --- | --- | --- | --- |
| S1 | Defer | Full | Done: three review rounds; the breaker's failure is a stated limitation and open question Q12 |
| S2 | Schema version 2 and its upgrade | Full | Done: three review rounds; on MySQL a late 0.1 apply can leave row 1 beside row 2, which is stated |
| S3 | The report of dead items | Full | Done: three review rounds. Round 2 found that failing reports could hold every lane, so reports and items now take turns on a lane. A lane that an attempt frees takes due reports first, and one that a report frees claims first, which replaces "before it claims" in the brief below. A report the worker learned of from no look waits up to an idle bound; this is stated and noted with Q12 |
| S3R | The architect's list after S3, only if an entry is taken | Refactoring | — |
| S4 | The release of 0.2.0 | Light | Not started |

### S1 · Defer

**Track:** full · **Branch:** `epic-2/sprint-01-defer` · **Implementer:** Opus 5.5, `xhigh` ·
**Needs:** the owner's approval of this plan, and `v0.1.1` tagged before S1 is merged.

- **Goal.** R1 and R2 on all three providers, as the contract below says.
- **First, the architect's entries,** as two commits before the contract, every test green and no
  assertion changed:
  1. `WorkAttemptEndedEventArgs` gets `internal TimeSpan? Delay`, the delay the attempt wrote, set by
     its internal constructor; the worker's wait reads it instead of `AttemptPolicy.GetRetryDelay`.
  2. Every case of `WorkAttempt.RunAsync`'s switches is named (`WorkHandlerResultEnum.Retry or null`,
     `AttemptWriteEnum.Release`); the required discard throws `UnreachableException`.
     `WorkWorker.EndAttemptAsync` names `Released` and `Refused` as an empty `break`.
- **Contract, public.**

  ```csharp
  public sealed class WorkHandlerResult
  {
      // Puts the item back without counting the attempt: it is waiting again, due delay after the database's now,
      // with the attempts it had before this claim. Its reason and a mark to run again are unchanged, and the lease
      // and the scope's hold end with the write. Not a failure: no reason is stored, no backoff applies, there is no
      // limit, and it is written as a defer also at the attempt limit and after the stop began. A holder whose lease
      // was reclaimed cannot defer (Refused). While the item waits, an enqueue of a coalescing item moves the due
      // time earlier only while the item's attempts are at zero; a key of a log or run item stays active. A zero
      // delay makes it due at once, so a handler that keeps deferring by zero claims it again and again.
      // ArgumentOutOfRangeException: delay is negative or above 3650 days, the rule of an enqueue's delay.
      public static WorkHandlerResult Defer(TimeSpan delay);

      // The delay of a Defer; null for the other results. For an application's tests, like Kind and Reason.
      public TimeSpan? Delay { get; }
  }

  public enum WorkHandlerResultEnum { Completed = 1, Retry = 2, GiveUp = 3, Defer = 4 }

  public enum WorkAttemptOutcomeEnum
  {
      // ... Completed = 1, Retried = 2, Dead = 3, Released = 4, Refused = 5,
      Deferred = 6,   // the handler deferred the item: waiting again after its delay, the attempt given back
  }

  public interface IWorkStore
  {
      // Releases a claimed item: it is waiting again, due delay after the database's now, with the attempts it had
      // before the claim. A mark to run again and the reason stay; the lease and the scope's hold end. The worker
      // passes zero at its stop and the handler's delay for a defer; the core passes zero to 3650 days. False when the
      // item is not held with the claim's fence, and nothing was written. Replaces ReleaseAsync(WorkClaim,
      // CancellationToken).
      Task<bool> ReleaseAsync(WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken);
  }
  ```

  - A new counter, `moltaro.work.deferrals`: a `Counter<long>` in `{item}`, tagged
    `moltaro.work.queue`, in the remarks table of `WorkMetrics`. It counts deferrals that the store
    wrote, not refused ones.
  - Documentation that changes with it: `WorkHandlerResult` and `Kind` (four results);
    `WorkItem.Attempt` (a defer gives the attempt back); `IWorkHandler`'s remarks and token (after a
    stop, anything but `Completed` or `Defer` is released); `WorkWorker.RunAsync`'s remarks;
    `WorkAttemptEndedEventArgs.Reason` (`null` for `Deferred`).
- **Contract, internal,** in `Moltaro.Work.Policy`, tested in folder `Policy`:

  ```csharp
  internal enum AttemptEndEnum { Completed = 1, Retry = 2, GiveUp = 3, Defer = 4 }
  internal enum AttemptWriteEnum { Complete = 1, Retry = 2, GiveUp = 3, Release = 4, Defer = 5 }

  // GetWrite: Defer for Defer at any attempt, the limit included, and also once the stop began; otherwise unchanged.
  public static AttemptWriteEnum GetWrite(AttemptEndEnum end, int attempt, int attemptLimit, bool stopping);

  // WaitState.Retried(retryAt) is renamed: after a retry or a defer, the next claimable time is at most dueAt.
  public WaitState DueAgain(DateTimeOffset dueAt);
  ```

  - `WorkChecks.CheckDelay(TimeSpan delay, string paramName)`: zero to `LongestQueueTime`; the
    enqueue's inline check in `WorkTransaction` moves here with its second user, `Defer`.
  - The worker writes `AttemptWriteEnum.Defer` as `ReleaseAsync(claim, delay)` and
    `AttemptWriteEnum.Release` as `ReleaseAsync(claim, TimeSpan.Zero)`.
  - On `Deferred`, the worker counts the deferral and applies `DueAgain(now + Delay)`. It marks a
    hold ended, as after `Retried`, so that a stop hands on once. It does not hand on at once, as
    after `Released`.
  - Hosting writes no log line for a defer.
- **Edits that state nothing new:** the rename to `DueAgain` in `WaitStateTests`; the release's new
  parameter in `RecordingWorkStore`, `HandOutWorkStore`, the conformance suite and the measurement
  program; the moved delay check.
- **To read, besides the rules:** the explanations `claim-lease-fence` and `waking`.
- **Acceptance.**
  - `Policy`: `GetWrite` returns `Defer` at attempt 1, at the limit and while stopping; `DueAgain`
    moves the claimable time earlier, never later, and a claim at it does not count as following a
    look that returned zero.
  - Conformance, new abstract class `DeferConformance`, on all three databases:
    1. A deferred item is not claimable before its due time and is claimable after it, by the
       database's clock. A defer of 3650 days ends at its whole duration.
    2. The claim after a defer has the same attempt number as the one that deferred.
    3. An item deferred at the attempt limit, and deferred more times than the limit, stays waiting
       and never dead.
    4. A defer by a holder whose lease was reclaimed is refused and writes nothing: `defer` joins
       the theory of the fenced writes in `RetriesConformance`.
    5. A deferred scoped item frees its scope: another item of the scope is claimed while it waits.
    6. A coalescing enqueue while a deferred item waits with its attempts at zero makes the due time
       the earlier of the two. After a failed attempt, the due time stays.
    7. A coalescing item marked while held keeps its mark through the defer, and runs once more after
       the deferred run completes.
    8. A log or run key stays active while its item is deferred: an enqueue reports `KeyActive`. A
       defer leaves the item's reason as it was.
    9. Through a worker: the outcome is `Deferred`, counted in `moltaro.work.deferrals`, not in
       `retries`; after the look or claim of the freed lane, no statement until the due time, then a
       claim without a signal; a defer after the stop began is written as a defer, and one of a
       scoped item hands on once.
    10. A defer costs one statement: it joins
        `A_retry_a_release_a_give_up_and_a_requeue_each_cost_one_statement_per_item`.
  - Hosting: a deferred attempt writes no log line.
  - Sample `12-Defer` (`DeferringWork`), on a worker without a host: a run queue `builds` whose
    handler defers for one second while an application table says an apply of the same application
    runs; the sample ends the apply, the build completes, and it prints the deferrals and attempt 1.
  - Documents:
    - concept: rule 7, a handler may defer; under Shapes, a deferred or released item keeps the
      attempts it had before its claim; §4, release with a delay; §9 Observability, deferrals;
    - `docs/storage.md`: the release row, and `attempts` (less those a release or a defer gave back);
    - `docs/guide.md`: Handlers (`Defer`, the build-and-apply example, the coalescing note, the zero
      delay); Metrics (`moltaro_work_deferrals_total` in Prometheus); Log lines (none for a defer);
    - `README.md`: a Status line for defer and its metric, and the samples table;
    - the explanations `claim-lease-fence` (the fenced writes) and `waking` ("A retry brings its own
      due time" becomes "a retry or a defer"), Markdown and HTML.
- **Breaker's targets, in order:**
  1. A defer by a stale holder, including one that races the reclaim, on each provider.
  2. The attempt count across defers, lost leases and the attempt limit: deferring never kills, and
     a lost lease still counts.
  3. The scope's hold after a defer: free at once, and never two holders.
  4. The coalescing enqueue and mark with a deferred item, at attempts zero and above zero.
  5. The wake at the defer's due time: no statement before it with a long delay, no spin with a zero
     delay beyond the handler's own.
  6. A defer during the stop.
- **Out of scope.** A limit or a reason for a defer; the retry's backoff; S2 and S3.

### S2 · Schema version 2 and its upgrade

**Track:** full · **Branch:** `epic-2/sprint-02-schema-version-2` · **Implementer:** Opus 5.5,
`xhigh` · **Needs:** S1 merged.

- **Goal.** R7 on all three providers. Schema version 2 adds the table of pending reports, created
  empty; no statement uses it before S3. `ApplySchemaAsync` brings a database from nothing or from
  version 1 to version 2, also with several calls at once. A migration tool gets each step's script,
  and `CheckDatabaseAsync` refuses version 1.
- **Contract, public.** On each of `PostgreSqlWorkStore`, `SqlServerWorkStore` and
  `MySqlWorkStore`:

  ```csharp
  public const int SchemaVersion = 2;
  // The script of one version: 1 creates version 1, as released in 0.1; a later version brings the one before it up
  // to that version. ArgumentOutOfRangeException outside 1 to SchemaVersion. Replaces the property SchemaScript.
  public static string GetSchemaScript(int version);
  ```

  - `ApplySchemaAsync` applies the scripts of 1 and 2 where there is no schema, of 2 at version 1,
    none at version 2, and refuses another version, as today.
  - `CheckDatabaseAsync` refuses version 1. Its message names both versions and says that
    `ApplySchemaAsync`, or the script of version 2, brings the database up. A 0.2 worker on version 1
    ends its run with it, as for any version that does not fit.
- **The schema, version 2.** Its script is `Schema/version-2.sql` on each provider, an embedded
  resource beside `version-1.sql`, which stays as released.

  ```text
  moltaro_work_report
    item_id  PK      the dead item's id; no foreign key, so that retention deletes the item alone
    queue            the item's queue
    fence            the fence of the claim whose give-up made the item dead
    due_at           when it may be taken: the give-up's now, then a take's now plus its lease
    index (queue, due_at)
  moltaro_work_schema: version 1 → 2
  ```

  - Types and collations are those of the same columns of `moltaro_work_item`. `CREATE TABLE` takes
    no lock on the item table on any of the three databases.
  - **Calls at once end with exactly one version row, 2.** On PostgreSQL and SQL Server, a call runs
    all its missing steps in one transaction; a loser re-reads the version and applies the steps
    still missing, so a 0.2 call that loses to a 0.1 call on an empty database applies step 2. On MySQL, whose DDL commits on its own, the script of version 2 runs again after a
    partial apply (`IF NOT EXISTS`). Its version write inserts 2 and deletes 1, so a late insert of
    version 1 by a concurrent call is removed, and the store reads the highest version. A call that
    finds a row 1 beside 2 deletes the row 1.
  - A 0.1 process on version 2 refuses it in `ApplySchemaAsync` and `CheckDatabaseAsync`. One that
    already runs keeps working, because version 2 only adds a table. An enqueue works from either
    version on either schema.
- **Edits that state nothing new:** `SchemaScript` becomes `GetSchemaScript(1)` and `(2)` in the test
  databases, the measurement program and the samples.
- **Assertions that change,** with the coordinator's agreement:
  - the three `SchemaScriptTests.The_script_applies_to_an_empty_database_and_records_its_version_which_is_SchemaVersion`
    apply both scripts in order and assert `2`;
  - `SchemaConformance.Where_the_schema_is_missing_the_check_of_the_database_refuses_it_naming_the_version_it_needs`
    asserts `"version 2"`;
  - MySQL's `ApplySchemaTests` cases of a partial apply run on the scripts of both versions.
- **Documentation that changes with it:**
  - `IWorkStore.ApplySchemaAsync` ("Version 1 is the only version so far") and
    `CheckDatabaseAsync`, and each store's remarks on its script;
  - concept §4, "apply the schema where it is missing or older", and D11 widened;
  - `docs/storage.md`, "The schema, version 2": the table, the steps, and the upgrade;
  - `docs/guide.md`:
    - Deployment: the upgrade from 0.1, its order (version 2 first, then the 0.2 workers), and the
      scripts for a migration tool;
    - each database's "Schema" bullet, which names `version-1.sql` and `SchemaScript`;
    - the limitations "One schema version" and "No migration runner";
  - `README.md`: the limitation "Schema version 1 is the only one so far".
- **To read, besides the rules:** the three `version-1.sql`, `SchemaConformance` and MySQL's
  `ApplySchemaTests`.
- **Acceptance,** in `SchemaConformance` on all three databases unless named:
  1. A version-1 database with items is brought to version 2 by `ApplySchemaAsync`, and its items
     are claimed after it.
  2. Two calls at once on an empty database, and two on a version-1 database, all end with one
     version row, 2.
  3. The scripts of `GetSchemaScript(1)` and `(2)`, applied in order as a migration tool does, give a
     database that `CheckDatabaseAsync` accepts.
  4. `CheckDatabaseAsync` refuses version 1, naming both versions.
  5. `GetSchemaScript` refuses 0 and 3.
  6. MySQL: a call after one that failed halfway through step 2 completes it, and a version-1 row
     inserted after step 2 is gone after the next call.
- **Breaker's targets, in order:**
  1. Concurrent `ApplySchemaAsync` on an empty and on a version-1 database, on each provider, also
     beside a 0.1 process's apply (the version-1 script and check).
  2. MySQL's partial applies, stopped after each statement.
  3. An upgrade under load: a version-1 database with items while 0.1 statements run.
- **Out of scope.** Any statement on the new table; a downgrade.

### S3 · The report of dead items

**Track:** full · **Branch:** `epic-2/sprint-03-dead-reports` · **Implementer:** Opus 5.5, `xhigh` ·
**Needs:** S2 merged.

- **Goal.** R3–R6 on all three providers: the give-up's statement writes a pending report when the
  item becomes dead, and the queue's worker calls `HandleDeadAsync` for it until a call succeeds.
- **The design.**
  - One row of `moltaro_work_report` exists exactly while a dead item's report is pending, with the
    fence of the claim that died. A report whose item is no longer dead with that fence is stale.
  - Every existing statement but the give-up and the look stays as it is: a requeue, a revival by an
    enqueue, and retention write nothing to the table.
  - **Lock order.** A give-up locks the item, then the report. A take locks its due reports and no
    item row, and reads their items in a later statement of the same round trip. At READ COMMITTED,
    each statement reads anew, so a take never judges a report by an item older than the report it
    locked. A give-up that replaces a report a take has locked waits for that take.
- **Contract, public.**

  ```csharp
  public interface IWorkHandler
  {
      // Reports a dead item: called for every item of the queue that becomes dead (given up by the handler, at the
      // attempt limit, or at a claim beyond it after a lost lease, without the handler), with the item as its last
      // attempt was claimed and the reason it was given up with. At least once: called again, after the report's
      // lease, until a call completes successfully, also after a crash of the worker; written to be idempotent, like
      // HandleAsync. It may come after a requeue that came meanwhile; never for a coalescing item that its give-up
      // revived; and not once the item was requeued or revived before its report, or deleted by retention. It runs on
      // a lane of the worker, beside attempts, and may run on several threads at once. Its token is cancelled when the
      // worker's stop begins and when the report's lease, WorkWorkerOptions.LeaseDuration from its take, ends: a call
      // longer than the lease never completes, and one that ignores its token may run beside the next taker's call for
      // the same item. An exception or a null task is a failure, raised as WorkWorker.Failed with the item. The default
      // does nothing, so every dead item's report completes at once.
      Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
  }

  // A pending report of a dead item, as a provider took it: the item as its last attempt was claimed, its reason, and
  // the fence of that claim. ArgumentNullException for item or reason; ArgumentOutOfRangeException for a fence below 1.
  public sealed class WorkDeadReport
  {
      public WorkDeadReport(WorkItem item, string reason, long fence);
      public WorkItem Item { get; }
      public string Reason { get; }
      public long Fence { get; }
  }

  public interface IWorkStore
  {
      // GiveUpAsync, remarks added: when the item becomes dead, the same statement adds its pending report, or replaces
      // the stale one of an earlier death, due at the database's now, with the claim's fence. A revived coalescing item
      // gets none. One statement, as before.

      // Takes up to count of the queue's due reports, due first, skipping those another transaction locks, and moves
      // each one's due time to the database's now plus lease, so that no other take returns it before then. count is 1
      // to 1,000, as a claim's. A report whose item is not dead with the report's fence (requeued, revived, or deleted
      // by retention) is deleted in the same round trip and not returned, so the list may be shorter while more are
      // due. One round trip, by the lock order of the brief.
      Task<IReadOnlyList<WorkDeadReport>> TakeReportsAsync(WorkQueue queue, int count, TimeSpan lease, CancellationToken cancellationToken);

      // Deletes the pending report when it still has the report's fence; false when it does not (completed by another
      // taker, or replaced by the report of a later death of the item), and nothing was written. One statement.
      Task<bool> CompleteReportAsync(WorkDeadReport report, CancellationToken cancellationToken);
  }

  // UntilReport: the time until the queue's next pending report may be taken; zero when one is due, null when none is
  // pending. The same statement as today computes it.
  public readonly record struct WorkNextDue(
      TimeSpan? UntilClaimable, TimeSpan? UntilExpired, TimeSpan? UntilReport, long Depth, TimeSpan? OldestDueAge);

  public sealed class WorkWorkerFailedEventArgs
  {
      // The dead item whose report failed: its HandleDeadAsync threw or returned a null task, and the report is taken
      // again after its lease. Null when a statement failed.
      public WorkItem? Item { get; }
  }
  ```

  - `WorkWorker.Failed` is raised for a failed report too. That raise does not delay the worker's
    passes, as a failed statement's does. No raise after the stop began.
  - Hosting: `ScopedWorkHandler<THandler>` forwards `HandleDeadAsync` to the handler resolved in a
    scope of its own, so `AddWorkWorker` needs no new member. `WorkWorkerService` writes a Warning,
    `EventId(5, "FailedReport")`, with the queue, the item's id and the exception, for a `Failed`
    with an item. `FailedWorker` stays for a statement.
- **Contract, internal,** in `Moltaro.Work.Policy`, tested in folder `Policy`:

  ```csharp
  // ReportAt (new, after ExpiredAt): LookedAt plus the look's UntilReport, or the earlier instant that ReportDue gave.
  // AfterEmptyTake (new): the last look followed a take that returned nothing at once after a look that said zero;
  // a reached ReportAt then counts as none until the idle bound, as AfterEmptyClaim does for a claim.
  public WaitState Looked(DateTimeOffset now, TimeSpan? untilClaimable, TimeSpan? untilExpired, TimeSpan? untilReport,
      bool afterEmptyClaim, bool afterEmptyTake);
  // A report is due at `at`: after a give-up of this worker, at its now; after a report that failed, at the client's
  // now after the take plus LeaseDuration. ReportAt becomes the earlier, and AfterEmptyTake is cleared.
  public WaitState ReportDue(DateTimeOffset at);
  // A take sent at sentAt spends a ReportAt it reached, and no later one.
  public WaitState ReportsTaken(DateTimeOffset sentAt);
  // GetDeadline gains Report, with a free lane only: the earliest of Claimable, Report and Expired, in that order at a
  // tie. Report, like Claimable, counts only when at most idleBound after LookedAt; otherwise IdleBound.
  internal enum WaitDeadlineEnum { Claimable = 1, IdleBound = 2, HandOn = 3, Expired = 4, Report = 5 }
  ```

  - The worker takes reports at a Report deadline, and on a freed lane when `ReportAt` is reached,
    before it claims. It takes up to its free lanes, with lease `LeaseDuration`, and none after the
    stop began.
  - Each report runs on a lane, on the thread pool, as an attempt does: no heartbeat, no scope. Its
    token ends at `LeasePolicy.GetLeaseEnd(takeSentAt, LeaseDuration)` and at the stop.
  - A success is followed by `CompleteReportAsync` with `CancellationToken.None`; its `false` is not
    reported. A look follows a report pass that did not fill the free lanes.
  - How `WorkLanes` holds a report is the implementer's.
- **Edits that state nothing new:** `WorkNextDue`'s new position and `Looked`'s new argument in every
  caller; `MoveClockAsync` also shifts the queue's `moltaro_work_report.due_at`; the doubles' new
  members.
- **Documentation that changes with it:**
  - `WorkWorker.Failed` ("for every statement that failed") and the remarks of `RunAsync`;
  - `WorkWorkerOptions.Lanes` (attempts and reports) and `LeaseDuration` (also a report's lease);
  - the remarks of `WorkNextDue` (the shortest of three durations);
  - concept: Terms, "Report"; §3, a rule 13, "A dead item is reported": at least once, until the
    report succeeds, the item is requeued or revived first, or retention deletes it; §4, take and
    complete the reports; §6, D17; §9, a row for rule 13;
  - "D1–D16" in `AGENTS.md` and `docs/work/process.md` becomes "D1–D17";
  - `docs/storage.md`: the new operations and the lock order; "What waiting costs" (`UntilReport` in
    the look, the empty take after a revived give-up); "Reading the tables" (the report table);
  - `docs/guide.md`: Handlers (`HandleDeadAsync`, the run-record example with the lost-lease case);
    Log lines (`FailedReport`); Limitations: every case in which the remarks of `HandleDeadAsync` say
    a report is not made, comes late or runs twice, and an item given up by a 0.1 worker during a
    rollout, or by a worker whose handler lacks `HandleDeadAsync`, which is reported to nothing; a
    backlog of stale reports, left by requeues or revivals while reports failed, drains at the free
    lanes per idle bound and delays the live reports behind it;
  - `README.md`: Status and the samples table;
  - the explanations `architecture` (the operations and the table), `waking` (the Report deadline,
    a step in its animation) and `claim-lease-fence` (the give-up writes the report), Markdown and
    HTML.
- **To read, besides the rules:** `WorkerConformance`'s case
  `A_due_item_locked_by_an_open_transaction_costs_no_statement_until_that_transaction_ends`.
- **Acceptance.**
  - `Policy`: the transitions and the deadline above, each a rule; among them, after an empty take
    at once after a look that said zero, a reached `ReportAt` gives no Report deadline before the
    idle bound.
  - Conformance, new abstract class `DeadReportsConformance`, on all three databases:
    1. An item whose last attempt lost its lease is dead at the next claim without its handler.
       Its report reaches `HandleDeadAsync` once: the item as last claimed (attempt limit + 1), with
       the beyond-limit reason.
    2. A handler's `GiveUp`, and a failure at the attempt limit, reach it with their reasons.
    3. A report that throws is taken again after its lease and called until it succeeds. Each
       failure raises `Failed` with the item.
    4. A dead item whose give-up committed while no worker reported it, the crash case, is reported
       by the next worker.
    5. A taken report is not returned again before its lease ends, and is after it. Many takers at
       once never return one report twice within its lease.
    6. A coalescing item revived at its give-up gets no report.
    7. A requeued item's pending report is dropped by the next take. Requeued and dead again, the
       item is reported again; a completion with the old fence is refused, and the new report stays.
    8. A take that has locked a stale report, while the item's new give-up replaces it, leaves the
       new report pending.
    9. A dead item deleted by retention before its report: the take drops the report.
    10. `UntilReport` is zero for a due report, the time to its lease's end once taken, and null when
        none is pending.
    11. A due report locked by an open transaction costs no statement until the idle bound.
    12. A give-up stays one statement, a take is one round trip, a completion one statement, and an
        idle worker's counts are unchanged.
    13. A handler without its own `HandleDeadAsync` leaves no pending report.
    14. A report holds no scope and takes a lane. No take after the stop began; a running report is
        cancelled at the stop and stays pending.
  - Worker tests over doubles, in `Moltaro.Work.Tests`: a due report goes before a claim on a free
    lane; the token ends at the report's lease end; a failure raises `Failed` with the item without
    delaying the passes, and none after the stop; a give-up whose result was lost, and a completion
    that fails, each with a double that commits and throws, leave the report to be taken again.
  - Hosting: `AddWorkWorker`'s handler gets `HandleDeadAsync` in a scope of its own; a failed report
    writes `FailedReport` at Warning.
  - Sample `13-DeadItems` (`ReportingDeadItems`), in a generic host with `AddWorkWorker`: a run queue
    whose handler keeps a run record (running, done, failed) in an application table, and whose
    `HandleDeadAsync` sets it to failed with the reason; one run given up by its handler, one failing
    until its attempt limit; the sample prints both records.
- **Breaker's targets, in order:**
  1. At least once: a crash between the give-up and the call, a lost give-up result, a report that
     throws and a completion that fails each report again; a revived item is never reported.
  2. Takes under concurrency on each provider: no two takers within a lease. Stale reports are
     dropped, never a live one, when a requeue and a new death race a take or a completion.
  3. No polling: no statement while idle; a due report wakes a worker without a signal; no take loop
     on locked or stale reports; a failing report retaken once per lease, not faster.
  4. The loop: reports and attempts share lanes; a stop with reports running; a report that ignores
     its token.
- **Out of scope.** A backoff, a limit or a metric for reports; other outcomes; the outcome of a
  revived item; a read API.

### S4 · The release of 0.2.0

**Track:** light · **Branch:** `chore/release-0.2.0` · **Author:** Opus 5.5, `high` ·
**Needs:** S3, and S3R if there is one.

- **Goal.** Everything needed to tag `v0.2.0`, as [branches and releases](branches.md#releases)
  says.
- **To read:** the technical writer's findings from its first reading of the whole documentation,
  made before this brief is completed; they become its acceptance.
- **Acceptance.**
  - The documents are compared with what exists, as `AGENTS.md`, "Documentation", says:
    `README.md`, `src/PackageReadme.md`, the guide, the concept, `docs/storage.md` and the
    explanations in both forms.
  - The measurement program runs again on the three databases, and README's figures are those of
    0.2.0.
  - `<Version>` is `0.2.1-dev`.
  - `CHANGELOG.md` has the section of 0.2.0, one line per paragraph: what is new (`Defer`, the report
    of dead items, `moltaro.work.deferrals`, `FailedReport`), the changes of the public contract,
    schema version 2 with how and in which order a 0.1 database is brought up, and the supported
    versions.
  - README's Status no longer says that Defer comes with the next version.
  - The limitation "A due time can wait for an idle bound" also names the route where a hand-on's
    claim fills the receiving worker's lanes, and "a later one known to this worker alone" no longer
    reads as if it contradicted "earlier" (S1's review, round 3).
  - What this epic delivered is in the product documentation, and this document is removed.
  - The open questions are gone through with the owner.
  - The technical writer reads the whole documentation a second time, beside the reviewer.
  - The coordinator tags `v0.2.0` on the owner's word for that version, once the pull request is
    merged and `main` is green.
- **Out of scope.** Any change of behavior.
