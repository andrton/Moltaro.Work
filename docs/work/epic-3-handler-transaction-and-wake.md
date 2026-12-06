# Epic 3: The handler's transaction, and a wake without an enqueue

**Status:** approved by the owner on 5 December 2026, after two rounds of independent review; standing permission given
([decision 9](#decisions-of-the-owner)). A change of the public contract that this plan does not write out goes by decision 10.

## Goal

Version 0.3.0 of every package, with two features that the first adopter asked for, in general terms:

- **The handler's transaction.** A queue option, off by default, under which the worker opens a transaction on the
  store's database for each attempt, the handler writes in it, and the worker writes the item's outcome in it before it
  commits. The handler's writes and the outcome commit together or not at all, and a holder whose lease was reclaimed
  commits none of its writes. It is for short, frequent items, for which the second transaction of today costs more
  than the work.
- **A wake without an enqueue.** `WorkClient.WakeAsync(queue)` wakes a queue's workers for work that a process which
  could not wake has written, and re-arms the queues after a lost signal.

It also answers open question Q12 ([decision 11](#decisions-of-the-owner)): a claim says when the queue's next item
falls due and whether a report is due, so that a busy worker hands its next due time on.

## Scope

**Included:** R1–R11, samples `14-HandlerTransaction` and `15-WakeWithoutEnqueue`, the explanation
`handler-transaction` in both forms, and the release of 0.3.0.

**Left out:** a transaction for `HandleDeadAsync`; a choice of the isolation level; any handling of a handler's own
commit; a lost commit result resolved; an integration with EF Core beyond the sample and the guide; a wake of every
queue at once, or one that says whether work waits; any change of the schema, which stays at version 2; batch enqueue.

## Requirements

| # | Requirement | Level | Today |
| --- | --- | --- | --- |
| R1 | A queue option `HandleInTransaction`, `false` by default, declared alike in every process of the queue, as `Scoped` is | Must | No |
| R2 | Under it, the worker opens a transaction on the store's database, at READ COMMITTED, for each attempt that runs the handler, and gives it to the handler. After a result it writes the outcome — completion, retry, give-up, defer, or the release after a stop — as the transaction's last statement, and commits. The handler's writes and the outcome commit together or not at all | Must | No |
| R3 | The fence decides in that transaction: a holder whose lease was reclaimed has its write refused, the transaction is rolled back with the handler's writes, and the attempt ends `Refused`. The outcome's write fails when the session is no longer in a transaction | Must | No: the fence exists, outside the handler's transaction |
| R4 | Whatever fails before the commit — the opening of the transaction, a throw or a `null` result of the handler, a failed enqueue in the transaction, the outcome's write — rolls the transaction back, and the attempt is written as a failure in a transaction of the store's own, as today: a counted retry, or a give-up at the limit. A write that throws is thus a counted failure, where without the option it leaves the item to its lease. A commit that fails leaves the item to its lease | Must | No |
| R5 | The heartbeat stays on its own connection and never waits for the handler's transaction. The scope's hold, the stop, the attempt timeout and the waking keep their rules | Must | Partly: the rules hold for two transactions |
| R6 | An enqueue through the handler's transaction commits with the outcome, and the worker wakes its queues after the commit | Must | No |
| R7 | R1–R6 on PostgreSQL, SQL Server and MySQL, held by one conformance class. For a result whose write succeeds, the option changes where it is written, never which | Must | No |
| R8 | `WorkClient.WakeAsync(queue)` sets the queue's signal as a wake after an enqueue does: idempotent, with no transaction, no enqueue and no statement, never waiting for a connection, and returning the set's `SignalSetResult` | Must | No: only `WorkTransaction.WakeAsync`, after an enqueue; the queue's key is internal |
| R9 | The measurement program counts on the client, per provider, the connections opened (a wrapping data source), the commands (as the conformance suite counts them), the transactions begun and the commits (a decorator of `IWorkStore` times the counts per operation of `docs/storage.md`, and the handler's own) per item, and the items per second, of a short item with the option off and on; README shows connections, round trips, statements and commits per item and the rate, with each driver's rule for a round trip (principle 13) | Must | No |
| R10 | The guide: when to use the option and when not, with the request's example and the join of EF Core, and the wake with the request's two cases; an animated explanation; samples 14 and 15; the concept, `AGENTS.md`, `docs/storage.md`, README; `CHANGELOG.md` 0.3.0; 0.3.0 on nuget.org | Release | No |
| R11 | Every claim also says, in its round trip and from the database's now, how long until the queue's earliest waiting item that was not due then falls due, and whether a report of a dead item was due. A worker whose claim filled its lanes hands that time on at that time, so that it waits for no lane of that worker and no idle bound, and takes such a report on the next lane of that worker that an attempt frees, not at its next look. A stopping worker hands on a due time that it knows. No command, round trip or option more | Must | No: a busy worker learns them only from a look, at the latest at its idle bound, and a stopping one hands on only after an attempt ended (Q12) |

## Acceptance

The adopter's acceptance is the floor. Here it is in the library's terms, with where each part is proven:

| Behavior | Proven by |
| --- | --- |
| For a result whose write succeeds, the option changes where the outcome is written, not what it is | `Policy`: `WritesInHandlerTransaction`; worker tests over doubles: each result makes the same write with the option on and off, only in another transaction (S1) |
| The handler's writes and the outcome commit together, for every result; with a reclaimed lease both roll back; a handler that throws leaves none of its writes, and its attempt is counted | Conformance on PostgreSQL, SQL Server and MySQL (S1) |
| Finishing an item costs one statement inside the handler's transaction, with no connection and no transaction of the store's own | Conformance asserts the statement (S1); the measurement program counts connections, begins, commands and commits per item on the client, and the rate (S3) |
| An item written through a client that does not wake is started by an idle worker within a wake-up after another client's `WakeAsync`, not at its idle bound | Conformance on all three (S2) |
| The guide documents the option with the request's example and when not to use it, and the wake with its two cases | S1 and S2, read again in S3 and S4 |
| A due time that only a busy or stopping worker knows waits neither for a lane of that worker nor for an idle bound, and a report that only a busy worker's claim found takes its turn on that worker's next freed lane, with no command more per claim | Policy, `WaitStateTests`; conformance on all three, S2A's cases, the claim's statement counts unchanged (S2A) |
| The coordinator tags `v0.3.0` on the owner's word for that version, and the packages are on nuget.org | S4 |

## The architect's review of Epic 2

The review is at `5c9450a`, whose tree is `main` at `e7953d2`. Three entries are joined to S1, as its first three
commits (S1, "First"), and two are refused, so no refactoring sprint follows Epic 2:

- **Entry 1, PostgreSQL's second entry point for its fenced writes:** joined. S1 gives each fenced write a transaction.
- **Entry 2, PostgreSQL's schema apply in SQL Server's shape:** refused. The code is correct and tested, and was fixed
  for the race of 42710 on 6 December 2026; saving about 15 lines risks a new race on a path that no sprint of Epic 3
  touches.
- **Entry 3, the names of the lanes and the worker:** joined, renames only. S1 changes `WorkWorker`, where the attempt's
  end and the stop's wait are, and reads `WorkLanes`.
- **Entry 4, `WaitState` naming `ReportAt <= LookedAt`:** refused. No sprint of Epic 3 changes the wait: S1 adds no
  transition, deadline or flag, and the three places compute one expression, each under a test.
- **Entry 5, the defer's helpers of the conformance suite and the two test names:** joined. S1 edits every fenced
  write of both classes, checks due times as those helpers do, and changes `claim-lease-fence`.

Its question 1, whether to merge `SchemaConformance.Two_calls_at_once_both_end_with_the_schema_in_place` into its
successor, is refused: both tests are cheap, and a refactoring removes no test. Its questions 2 to 4 and its "What Epic 3
will find hard to extend" are answered in S1's contract and design.

## Decisions of the owner

Taken on 5 December 2026:

1. This is Epic 3, released as 0.3.0 after Epic 2's 0.2.0, without delaying it. The sprint of the handler's
   transaction starts once Epic 2's S3 is merged, because it changes the same writes of a holder. The owner wants the
   handler's transaction documented well.
2. The wake without an enqueue is part of Epic 3 and released in 0.3.0, with the handler's transaction; not earlier.
3. Its contract is a method of `WorkClient`, `Task<SignalSetResult> WakeAsync(WorkQueue queue, CancellationToken
   cancellationToken = default)`, which returns the `SignalSetResult` of Moltaro.Signals' set: `Applied` with the number
   of live groups, or `Unavailable` when the set was not confirmed. `WorkTransaction.WakeAsync`, which returns nothing,
   stays as it is.
4. No sprint of Epic 3 merges before `v0.2.0` is tagged, so that 0.2.0 holds exactly Epic 2. A sprint may start
   earlier; its merge waits.
5. The option is `WorkQueueOptions.HandleInTransaction`, mirrored by `WorkQueue.HandleInTransaction`, `false` by
   default.
6. The handler reaches the attempt's transaction through `WorkItem.Transaction`, a `WorkTransaction?` set under the
   option: one handler interface.
7. README and the guide say "its writes in that transaction commit only together with the outcome of its attempt", and
   never "exactly once"; the coordinator refined the owner's "the item's outcome", since a retry commits them too.
8. The meaning of the changed D3, §7's non-goal, rules 2 and 9 and principles 1, 2 and 10 below is approved: their words
   may be refined, not their meaning.
9. The plan is approved after at most two rounds of independent review, without the owner reading it. Standing
   permission as in Epic 2: push, pull request, squash of a closed sprint once every CI job passed, and the tag
   `v0.3.0` after `v0.2.0`.
10. While the owner is away, the coordinator decides a new owner-level question — a contract change outside this plan,
    an exception to the rules, a finding that touches a guarantee — by its recommendation when every guarantee is kept,
    and reports it; one that weakens a guarantee or drops a requirement waits for the owner, its version untagged.

Taken on 6 December 2026:

11. Open question Q12 is answered: do it, before 0.3.0. A claim also says how long until the queue's next item falls
    due and until its next report, so that a busy worker always knows its next due time and hands it on, with no added
    round trip. It covers a retry's or a defer's due time that a busy worker wrote, an item whose wake reached only it,
    and a report that it learned of from no look. It is sprint S2A, after S2 and before S3, so that S3's measurement
    measures the release. The owner's choices of S2A's contract, the same day: the name `UntilDue`; the next report as a
    flag `ReportDue`, the only report time that a busy worker misses; and a stopping worker hands on a due time that it
    knows.

## Decisions and principles that change

Approved in their meaning (decision 8); S1 writes them with the behavior. The writes commit with every outcome, a
retry's and a defer's included, so "at most once" holds per attempt. D3 changes; D1–D17 stay, none is added.

**Concept, D3.** Today: "At least once, with fencing; no exactly-once" | "Exactly-once needs the handler's effects in the
same transaction, which a general library cannot own". New:

> | D3 | At least once, with fencing; no exactly-once execution. Under the queue's option `HandleInTransaction`, a handler's
> writes in the transaction that the worker opens for its attempt commit only together with that attempt's outcome, and
> only while the attempt's claim holds the item | A handler may run again after a lost lease, and a general library
> cannot own a handler's effects outside its database. The writes in that database it can fence: the outcome is the
> last statement of the handler's transaction, so a holder whose lease was reclaimed rolls its writes back, and an
> item's completion commits with the writes of one attempt alone |

**Concept, §7, the non-goal.** Today: "exactly-once execution;". New:

> - exactly-once execution: a handler may run more than once for an item. Under `HandleInTransaction` its writes in the
>   worker's transaction commit only with its attempt's outcome, but its other effects, such as a mail it sends, may
>   happen more than once;

**Concept, rules.** Rule 2, its last sentence, "The library never commits or rolls back the application's
transaction.", becomes "The library never commits or rolls back a transaction that the application began." Rule 9 gains
a last sentence: "Under the queue's option `HandleInTransaction`, the handler's writes in the transaction that the worker
opens for its attempt commit only together with that attempt's outcome, which the fence refuses to a holder whose lease
was reclaimed."

**`AGENTS.md`, principle 1.** Its last sentence, "The application commits or rolls it back; the library never does.",
becomes:

> The application commits or rolls back every transaction it began; the library never does. The one transaction that
> the library opens for an application's writes is a handler's, under the queue's option `HandleInTransaction`: the
> library begins it, the handler writes and enqueues in it, and the library commits it with the outcome of its attempt or rolls
> it back.

**`AGENTS.md`, principle 2.** It gains a last sentence, so that it states what D3 now promises:

> Under `HandleInTransaction` the fence covers the handler's writes in its transaction too: they commit only together
> with the attempt's outcome, which a holder whose lease was reclaimed cannot write.

**`AGENTS.md`, principle 10.** Its first sentence, "No lock is held across an `await` of the application's handler.",
becomes:

> No lock of the library is held across an `await` of the application's handler. Under `HandleInTransaction` the
> handler's transaction is open while the handler runs and holds the locks of the handler's writes and enqueues, as a
> caller's transaction holds those of its enqueues; the library's fenced write in it comes after the handler returned,
> as its last statement.

## Sprints

### Rules for every sprint

- **The process.** The [development process](process.md); on the full track the contract, tests and implementation
  commits, and a reviewer, a breaker and a technical writer beside the implementer, all at `xhigh`.
- **Branches.** `epic-3/sprint-<nn>-<name>`, `epic-3/sprint-02a-next-due-times` for the added S2A, and
  `chore/release-0.3.0` for S4.
- **Models and effort.** Every agent is Opus 5.5, at the effort of [Models and effort](process.md#models-and-effort).
- **To read, for every sprint,** as on `main` when it starts: `AGENTS.md`, the concept, the
  [development process](process.md), [branches and releases](branches.md), `docs/storage.md`, `docs/guide.md`, and this
  plan with the owner's decisions.
- **Tests,** as in Epic 2: a behavior not implemented yet skipped with `SkipReason`; a provider's test project fails,
  never skips, without its database; the database's clock moved with `ConformanceDatabase.MoveClockAsync`.
- **Samples.** Each runs to the end with `dotnet run`, on PostgreSQL through `MOLTARO_WORK_POSTGRESQL`; in the contract
  commit it reports `Stops here: <what> is not implemented yet.`. The owner judges the contract by the samples.

### Order

```text
(Epic 2 S3 merged) ── S1 the handler's transaction ── S2 the wake ── S2A the next due times in the claim ── S3 measurement and explanation ── architect's review ── S3R the architect's list ── S4 release 0.3.0
```

The handler's transaction goes first: it is the longer sprint, and it may start once Epic 2's S3 is merged, while Epic 2
finishes. The wake touches none of its code and follows. Each sprint is one behavior, reviewed alone. The architect's
review comes before the release, so that a refactoring lands in 0.3.0. S2A, added by decision 11, follows the wake and
changes the claim and the worker's wait; it comes before S3, so that S3 measures the claim of the release.

### Status

| Sprint | Result | Track | Status |
| --- | --- | --- | --- |
| S1 | The outcome written in the handler's transaction | Full | Done: three review rounds. On SQL Server the fenced write in a given transaction also refuses a session not in exactly one transaction, a guard in the same command, so a nested `BEGIN TRANSACTION` of the handler is a counted failure and never a false `Completed`. A handler that ends the transaction itself has its later writes outside the fence; this is stated per database, with the writes after its own `BEGIN TRANSACTION` on SQL Server, which keep their locks until the pool reuses the connection |
| S2 | A wake without an enqueue | Full | Done: two review rounds, and the breaker's probes all passed. Sample 15 waits until its worker is idle before the tool commits, through the depth gauge, only to show that the wake alone starts the run; the guide says `Groups` is 1 or more while a worker listens |
| S2A | The next due times in the claim | Full | Done: two review rounds, and the breaker's probes all passed. MySQL's last `SELECT` reads the next due time by a scalar subquery over the one-row derived table, as `EXPLAIN` showed, and a stale-statistics case bounds its rows examined. `UntilDue` says that a locked item's commit wakes a worker and the idle bound covers its rollback, and that a provider rounds the time up. A due time that only a crashed worker knew waits for another worker's idle bound, stated in the guide |
| S3 | The measurement and the explanation | Light | Done: two review rounds. MySqlConnector resets each connection it takes from the pool with a request of its own, so MySQL's round trips per item count one per connection opened. All of README's figures come from one run on a quiet machine at the sprint's head, with S2A's claim; on SQL Server the rate with the option on stays about the same as off in that run |
| S3R | The architect's list of Epic 3: two entries | Refactoring | Done: two review rounds. The four fenced writes of `IWorkStore` also list `ObjectDisposedException`, which Npgsql throws when the PostgreSQL store reads the connection of a disposed transaction, as `WorkTransaction.EnqueueAsync` does; the reviewer confirmed each driver's behavior with a probe |
| S4 | The release of 0.3.0 | Light | Not started |

### Before S1: what is confirmed against the code

Confirmed by the planner on 6 December 2026 against `main` at `e7953d2`, where Epic 2's S3 is merged and no S3R follows:

- the four fenced writes `CompleteAsync(claim)`, `RetryAsync(claim, delay, reason)`, `GiveUpAsync(claim, reason)`, whose
  statement writes the pending report, and `ReleaseAsync(claim, delay)`, each with its token last. S3's lock order, a
  give-up locks the item and then the report and a take locks reports and no item, holds in the handler's transaction,
  because the give-up is its last statement;
- `WorkAttempt.RunAsync` and `WorkWorker.EndAttemptAsync` as S3 left them. `HandleDeadAsync` and
  `WorkWorkerFailedEventArgs.Item` get the provider's item, so no transaction, and `Item` is `null` for a failed
  statement, a failed commit included;
- reports and attempts share the lanes and take turns on a lane (`WaitState.TakesFirst`, `IsReportDue`), and a report
  runs with no transaction; S1's design, "Reports", says what the option changes;
- the doubles `RecordingWorkStore` (`Moltaro.Work.Tests`) and `HandOutWorkStore` (`Moltaro.Work.TestSupport`), and
  `FakeDbTransaction`, which records no commit or dispose yet (S1's worker tests); the samples' last number, 13; the
  schema's version, 2;
- Q12 is the one open question. It concerns the claim and the wait, not the writes of a holder, and holds alike with the
  option, so S1 leaves it open.

### The study, S1's first step

The first epic's study did not cover an outcome written in the transaction of the work, so S1 begins with a bounded
study of its own ([process](process.md#a-study-comes-before-a-design)). It changes no file, so the coordinator may run it
before S1's branch is cut; the planner reads its report before confirming the contract. Done on 5 December 2026, with
the drivers the library declares; S1's contract and design below are confirmed against it.

- **First, on each server:** what each driver does with a command after a raw `COMMIT` or `ROLLBACK`, and on MySQL
  after a caught deadlock (1213) or an implicit commit; it chooses the mechanism of "A transaction that the session left".
- **Sources,** at pinned commits, each licence checked first:
  - River (MPL-2.0): `JobCompleteTx`, and how its executor treats a job that the work completed in its own transaction.
    Read for ideas only; nothing is ported or adapted, and S1's pull request lists the ideas taken
    ([process](process.md#code-modelled-on-another-project)): the outcome written in the work's transaction by a guarded
    statement; a committed outcome final, nothing written after the commit; a failure rolled back first and written
    afterwards. `JobCompleteTx` has no fence, so a stale worker completes a rescued job: ours writes the fenced outcome
    last.
  - Que (MIT): a job's work and its finish in one transaction, which the study confirmed in the source.
- **Questions:** who opens the transaction; what guards the outcome against a holder that lost the job; which outcomes
  it holds; a failure, a timeout, the stop and a lost commit result; the costs and limits each documents. A finding
  that would change the contract goes by decision 10 before the contract commit.

### S1 · The outcome written in the handler's transaction

**Track:** full · **Branch:** `epic-3/sprint-01-handler-transaction` · **Implementer:** Opus 5.5, `xhigh` · **Needs:**
nothing more: Epic 2's S3 is merged without an S3R, the study is done and this contract is confirmed. It may start
before `v0.2.0` is tagged, and is merged only after it.

- **Goal.** R1–R7, as the contract below says.
- **First, the architect's entries** of [its review](#the-architects-review-of-epic-2), as three commits before the
  contract, each with every test green and no assertion changed:
  1. Entry 1: the coalescing arm of `PostgreSqlWorkStore.CompleteAsync` calls `WriteHeldAsync(CompleteCoalescingSql,
     claim, [], cancellationToken)`, as SQL Server's does; `CompleteCoalescingAsync` is deleted, and the comment of
     `WriteHeldAsync` says "as EndingHold or CompleteCoalescingSql makes it".
  2. Entry 3: in `WorkLanes`, `_running`, `Start` and `TakeEnded` become `_attempts`, `StartAttempt` and
     `TakeEndedAttempt`, beside `_reports`, `StartReport` and `TakeEndedReport`, and its comments say "the task of each
     attempt"; in `WorkWorker`, `EndRunAsync` becomes `FreeLaneAsync` and `EndAttemptsAsync` `EndLanesAsync`.
  3. Entry 5: `ClaimsAnyAsync`, static beside `ClaimBatchAsync`, and `AssertEndsAtItsWholeDurationAsync` with
     `BeforeTheEnd`, over `MoveClockAsync`, move from `RetriesConformance` and `DeferConformance` into
     `ConformanceDatabase`. The theory `A_retry_a_give_up_or_a_release_with_a_reclaimed_fence_is_refused_and_writes_nothing`
     becomes `A_retry_a_give_up_a_release_or_a_defer_with_a_reclaimed_fence_is_refused_and_writes_nothing`, and the fact
     `A_retry_a_release_a_give_up_and_a_requeue_each_cost_one_statement_per_item` becomes
     `A_retry_a_release_a_defer_a_give_up_and_a_requeue_each_cost_one_statement_per_item`; step 6 of
     `claim-lease-fence`, in both forms, names the theory's new name without "whose case `defer` holds the defer".
- **Contract, public.**

  ```csharp
  public sealed class WorkQueueOptions
  {
      // Whether the worker runs the handler in a transaction that it opens on the store's database for each attempt, and
      // writes the attempt's outcome in it as its last statement before it commits: the handler's writes and the outcome
      // commit together or not at all, and a holder whose lease was reclaimed has its write refused and the transaction
      // rolled back. For short items whose work is writes to the store's database. false by default.
      public bool HandleInTransaction { get; set; }
  }

  public sealed class WorkQueue
  {
      // As WorkQueueOptions.HandleInTransaction says.
      public bool HandleInTransaction { get; }
  }

  public sealed class WorkItem
  {
      // transaction: the attempt's transaction, which Transaction returns; null by default. A provider passes none, the
      // worker passes the attempt's, and an application may pass one of its own to test its handler. Not checked.
      public WorkItem(WorkQueue queue, long id, string? key, string? scope, string? payload, int attempt,
          WorkTransaction? transaction = null);

      // The transaction of this attempt, in a queue whose HandleInTransaction is on: open, at READ COMMITTED, on a
      // connection of the store's own. The handler writes in it through Connection and DbTransaction and enqueues through
      // it, last. It never ends it: no commit, rollback or dispose, and, on MySQL, no statement that commits implicitly,
      // such as DDL or LOCK TABLES. After a database error of its own statements it throws; on PostgreSQL and SQL Server
      // it may instead recover through a savepoint of its own, while on MySQL a deadlock has already rolled the
      // transaction back. It does not change its isolation, use it once its task has completed, or call WakeAsync: the
      // worker wakes the queues enqueued into after its commit. Null in a queue without the option, and in an item that
      // no handler got for an attempt, such as that of AttemptEnded or of HandleDeadAsync.
      public WorkTransaction? Transaction { get; }
  }

  public sealed class WorkTransaction
  {
      // The joined transaction, so that code that gets this object writes in the same transaction.
      public DbTransaction DbTransaction { get; }

      // The transaction's connection, as Join read it; unlike DbTransaction.Connection, never null.
      public DbConnection Connection { get; }
  }

  public interface IWorkStore
  {
      // Opens a connection of the store's own and begins a transaction on it at READ COMMITTED, for an attempt of a queue
      // whose HandleInTransaction is on. The caller owns both: it commits the transaction or disposes it uncommitted,
      // which rolls it back, and then disposes the connection. It sends nothing but the driver's begin.
      Task<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken);

      // Each fenced write that ends a hold takes a first parameter, transaction: one that BeginTransactionAsync of this
      // store began, in which the write runs as its one command and which it leaves uncommitted; null for a transaction
      // of the store's own, which it commits, as before. In a given transaction it fails, sending at most its one
      // command and changing no row, when the session is no longer in a transaction. Nothing else changes: the fence,
      // the wait for a transaction that locks the item's row, the effect on the item, one command, the time of the
      // statement, not of the transaction's start. ArgumentException for a transaction whose connection is not of the
      // provider's database, as EnqueueAsync.
      Task<bool> CompleteAsync(DbTransaction? transaction, WorkClaim claim, CancellationToken cancellationToken);
      Task<bool> RetryAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, string reason, CancellationToken cancellationToken);
      Task<bool> GiveUpAsync(DbTransaction? transaction, WorkClaim claim, string reason, CancellationToken cancellationToken);
      Task<bool> ReleaseAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken);
  }
  ```

  - No new outcome, metric or log line: a refused write in the handler's transaction is `Refused` and its Warning, as
    today; a failed commit is `Failed` and its Error.
  - Documentation that changes with it: the remarks of `WorkTransaction` (the library commits or rolls back the
    attempt's transaction, and wakes after its commit); `IWorkHandler` (where the outcome is written, and that the
    handler writes in `item.Transaction`); `WorkWorker.RunAsync` (the writes in the handler's transaction, the failures
    before and at the commit); `WorkWorker.Failed` (a failed commit, with no item, leaves its item to its lease);
    `IWorkStore` (a fenced write runs in a given transaction or in its own).
- **Contract, internal,** in `Moltaro.Work.Policy`, tested in folder `Policy`:

  ```csharp
  // AttemptPolicy: whether the outcome of an attempt is written in the handler's transaction: in a queue with
  // HandleInTransaction, after the handler returned a result, while no enqueue in that transaction failed. Otherwise the
  // handler's transaction, if there is one, is rolled back first and the outcome is written in a transaction of the
  // store's own. GetWrite is unchanged: for a result whose write succeeds, it decides which write, this decides where.
  public static bool WritesInHandlerTransaction(bool handleInTransaction, bool returnedResult, bool enqueueFailed);
  ```

  - `AttemptEndEnum` stays: `returnedResult` tells a failure from a requested `Retry`, which both end as `Retry`.
  - `WorkTransaction` gets `internal Exception? EnqueueFailure`, the exception of a failed enqueue, kept where its flag
    is set today.
  - `WorkAttempt.RunAsync` under the option, in this order:
    1. A claim beyond the attempt limit gives up in the store's own transaction, as today, and begins none.
    2. `BeginTransactionAsync` with the handler's token; the worker joins it through its client and gives the handler
       a copy of the claim's item with that `WorkTransaction`; the claim keeps the provider's item, which `AttemptEnded`
       carries. A failure or a cancellation of the begin is the attempt's failure, as a throw of the handler is.
    3. After a result, while no enqueue failed: the write that `GetWrite` gives, with the transaction and
       `CancellationToken.None`. `true`: commit without a token, dispose, then `WakeAsync` of the attempt's
       `WorkTransaction` without a token, as after a requeue: on a connected client the lane waits for the host's
       answer, at most `DeadPeerTimeout`, and an `ObjectDisposedException` is caught. `false`: dispose uncommitted,
       `Refused`, no wake.
    4. Otherwise, and when that write throws: the transaction and its connection are disposed uncommitted first, so
       that the write in the store's own transaction never waits for a lock of the handler's transaction, such as the
       item's row after an enqueue of its own key. Then the write that `GetWrite` gives for a failure, with the
       exception: the handler's, the begin's, the write's, or for a failed enqueue an `InvalidOperationException`
       saying that an enqueue in the handler's transaction failed, with the enqueue's exception as its inner exception.
    5. A commit that throws: dispose, and the run faults, so that `Failed` is raised and the item is left to its lease.
       The worker does not know whether the commit happened, so it writes nothing more and wakes no queue.
    6. Before `RunAsync` returns, on its thread, every path disposes the transaction and then the connection kept at the
       join, `WorkTransaction.Connection`, because SqlClient and MySqlConnector clear `DbTransaction.Connection` at the
       commit.
- **The design.**
  - **Every result commits the handler's writes.** `Completed`, `Retry`, `GiveUp`, `Defer`, and the release into which
    the stop turns a `Retry` or a `GiveUp`: a result is the handler's decision, and its writes go with it. A handler
    that wants its writes undone throws.
  - **The line is the commit.** Before it the worker knows that nothing committed, so a failure is an attempt that
    failed, counted, with its reason and backoff. At the commit it does not know, so the item is left to its lease, as
    a failed write is today, and claimed again as its next attempt; its writes committed with its outcome or not at
    all. The faulted run pauses the worker for `FailureDelay`, so a deferred constraint that fails at every commit costs
    a lease and a pause per attempt; a commit that did happen wakes no queue, whose items wait up to an idle bound.
  - **The fence.** The outcome's write is the transaction's last statement and the only one that locks the item's row,
    unless the handler enqueues into its own item. A stale holder's write finds the item held with another fence, and
    the transaction rolls back. While the handler enqueues last, a stale holder and the new one wait for each other
    only on the application's rows, and the stale one then reaches its refused write and rolls back.
  - **A transaction that the session left.** The fenced write in a given transaction fails, sending at most its one
    command and changing no row, when the session is no longer in a transaction: after a commit or rollback by the
    handler, and on MySQL after a statement that commits implicitly or a deadlock that rolled the transaction back;
    otherwise SqlClient and MySqlConnector run it in autocommit, and on MySQL a stale holder's write passes the fence and
    frees the new holder's item and scope. The worker then takes step 4. The mechanism, as the study found it on each
    server; the implementer chooses otherwise only for a reason that a test shows. Case 5 holds it.
    - PostgreSQL: Npgsql refuses a command on a completed transaction, so the write is bound to the given transaction,
      as it is today, and nothing more.
    - SQL Server: the provider reads `SqlTransaction.Connection` before it sends, which SqlClient sets to null once the
      server reported the transaction's end.
    - MySQL: `SAVEPOINT s; RELEASE SAVEPOINT s;` at the head of the write's command: in autocommit the savepoint ends
      with its statement, the `RELEASE` fails and stops the command. Two statements more, no round trip.
    - One limitation: a handler that commits and then begins again may pass the check, so its writes before that
      commit committed without the fence: on MySQL by `COMMIT` then `START TRANSACTION`, and perhaps on PostgreSQL by
      `Commit()` then `BeginTransaction()`, if Npgsql hands back the same recycled transaction. The handler's rule
      forbids it; S1's acceptance finds each database where it passes.
  - **One fenced write per provider.** Each provider sends a fenced write through one method, in the given transaction
    or in one of its own. The translation of a cancellation that SqlClient or MySqlConnector reports as its own error
    is not copied a third time beside `InOwnTransactionAsync` and `EnqueueInTransactionAsync`.
  - **The handler's rule,** as `WorkItem.Transaction` states it. On PostgreSQL an error aborts the transaction, which
    fails the outcome's write anyway. On SQL Server many errors, such as a constraint violation or a lock timeout, undo
    only their statement, and on MySQL a lock wait timeout does: a handler that swallowed one would commit the rest of
    its writes with the outcome, which the library cannot see.
  - **The stop and cancellation.** The handler's token is cancelled as today: at the stop, at the attempt timeout, at
    the lease's end. A command of the handler that its token cancels fails, the handler throws, and the transaction
    rolls back. The outcome's write and the commit take no token, as a write does today, so a result after the stop is
    committed.
  - **The attempt timeout** cancels the handler's token and nothing else, as today. The transaction is open as long as
    the handler runs; the guide recommends a short `AttemptTimeout` for such a queue.
  - **The heartbeat** runs on the loop, on a connection of the store's own, as today. It skips a row that another
    transaction locks and holds its own locks for one statement, and the handler's transaction locks the item's row only
    in its last statement; the commit runs on the attempt's thread, never waiting for the loop. So neither waits longer
    than the other's commit.
  - **Enqueues last.** Every enqueue in the handler's transaction locks rows of the library until the commit, so a
    handler enqueues last, after its other writes. An enqueue of its own key makes the heartbeat skip its own claim, as
    a caller's enqueue does today. One of a key whose item another lane or worker holds keeps that holder's heartbeat
    from renewing its lease, whose end then cancels its handler, and makes its outcome's write wait for this commit. Two
    handlers that enqueue into each other's keys deadlock, and the database fails one attempt. On MySQL an enqueue of a
    new key that raced another keeps its gap lock until the commit.
  - **The scope's hold** is taken by the claim and ended by the outcome's write, visible at the commit, as today; after
    a rollback the write in the store's own transaction ends it.
  - **Reports.** The option changes nothing of a report: `HandleDeadAsync` gets the provider's item, on a lane with no
    transaction, and its completion takes a connection of its lane, within the `Lanes` + 1 below. Reports and attempts
    take turns on a lane as Epic 2's S3 left them: an attempt frees its lane once its commit and its wake are done, so the
    report of a give-up written in the handler's transaction is visible when that lane takes reports first. After a
    commit that fails, the worker learns of no report, which waits for its next look, as one that another worker left.
  - **The isolation** is READ COMMITTED on all three databases, which the fenced writes rely on, and is not an option:
    on PostgreSQL set at the begin; on SQL Server under READ_COMMITTED_SNAPSHOT ON, which the check already requires; on
    MySQL set for the session at the begin, as MySqlConnector does. A handler that raises it, as SQL Server allows inside
    a transaction and PostgreSQL before its first query, is not supported. Due times come from the statement's time on
    each database, so a long handler moves no due time (rule 12, held by the review of the SQL).
  - **An enqueue through the handler's transaction** goes through `item.Transaction.EnqueueAsync`, commits with the
    outcome and wakes after the commit. A failed enqueue that the handler caught makes the attempt a failure, because a
    commit would keep the handler's writes without the item, the rule that `WorkTransaction` keeps today. An enqueue
    through a transaction that the handler joined itself is not woken: its items start at the idle bound.
  - **EF Core** joins with `Database.SetDbConnection(item.Transaction.Connection, contextOwnsConnection: false)`, or a
    `DbContext` built over that connection, and then `Database.UseTransactionAsync(item.Transaction.DbTransaction)`,
    before its first use; `Database.CurrentTransaction` is then the joined one, and `SaveChanges` never runs inside a
    `BeginTransaction` of its own. It joins without a retrying execution strategy: the worker retries the attempt.
  - **Connections.** An attempt holds one connection for its handler, and the worker's loop needs one more, so the pool
    holds at least `Lanes` + 1 connections per worker of the process, besides the application's own; otherwise the
    heartbeat waits for a connection until its lease ends.
  - **Lock order with the application.** In the handler's transaction the application's rows are locked before the
    library's. An application transaction that enqueues the item's key and then writes rows that the handler writes can
    deadlock with it; the database ends one of them, and the handler's is then an attempt that failed. The application
    writes its rows before its enqueue, as the request's example does.
- **Edits that state nothing new:** `null` as the first argument of the four fenced writes in every caller: the core's
  path without the option, the conformance suite with `ConformanceDatabase.WriteAsync`, MySQL's `Store` tests and the
  measurement program; the new parameter and `BeginTransactionAsync` in `RecordingWorkStore` and `HandOutWorkStore`.
- **To read, besides the rules:** the study's report; the explanations `claim-lease-fence` and `waking`;
  `docs/storage.md`, "A fenced write in a deadlock" and MySQL's "The enqueue"; the lock order in the comment of
  `MySqlWorkStore.WriteHeldAsync`; `WorkerConformance`'s case
  `A_due_item_locked_by_an_open_transaction_costs_no_statement_until_that_transaction_ends`; "S3 · The report of dead
  items" in `docs/work/epic-2-defer-and-dead-reports.md` at `e7953d2`.
- **Acceptance.**
  - `Policy`: `WritesInHandlerTransaction` is true only with the option, a result and no failed enqueue.
  - Worker tests over doubles, in `Moltaro.Work.Tests`. `HandOutWorkStore` records the transaction of each fenced write
    and begins a `FakeDbTransaction`, which records its commit and dispose and can commit and then throw:
    1. With the option: the begin, the handler with `item.Transaction` over that transaction, the write with it, the
       commit, the dispose, the wake of the queues enqueued into, in that order, as step 3 says; `AttemptEnded` carries an item without a
       transaction. Without it: no begin, and `item.Transaction` is `null`.
    2. Each result makes the same write with the same arguments with the option on and off, but for its transaction.
    3. A refused write: disposed uncommitted, `Refused`, no wake.
    4. A throw, a `null` result, a failed enqueue, a failed begin and a write that throws: the transaction is disposed
       before the write in the store's own transaction, which is the failure's, with its exception; at the limit a
       give-up, after the stop a release.
    5. A commit that throws, with a double that commits and throws: `Failed`, no `AttemptEnded`, no wake, both disposed.
    6. A claim beyond the limit begins no transaction.
  - Conformance, new abstract class `HandlerTransactionConformance`, on all three databases, through a worker whose
    handler writes a row of an application table through `item.Transaction`:
    1. For each shape: while the handler waits after its write, another connection sees neither its row nor a change of
       the item; after `Completed`, both are there: a coalescing or log item deleted, a run finished.
    2. `Retry`, `GiveUp` and `Defer` each commit the row with their write: waiting after the backoff with the reason;
       dead with the reason and its pending report; waiting after the delay with the attempt given back.
    3. A stale holder: the handler waits after its write, its lease ends by the database's clock and another store
       claims the item; then each result is refused, its row is absent, and the item stays held by the new claim with
       its scope row.
    4. A handler that throws after its write, and one that returns `null`: the row is absent, the item waits for its
       retry with the reason and its attempt counted, and at the attempt limit it is dead.
    5. The transaction ends before the outcome, after the handler's write: the server ends the session; or the handler
       ends the transaction while the session lives, by a raw `COMMIT`, and on MySQL by a caught deadlock, against a
       transaction that writes more rows so that InnoDB picks the handler's as its victim, and by a statement that
       commits implicitly; each variant a test of its own. The handler returns `Completed`; the outcome's write fails,
       and the item waits for its retry with its attempt counted, written in the store's own transaction. With the
       lease reclaimed before the outcome, the new claim's item and scope row are untouched.
    6. An enqueue into another queue through `item.Transaction` commits with the outcome, and that queue's worker starts
       the item without a clock moved; after a throw nothing is enqueued.
    7. An enqueue of the item's own coalescing key with a delay, then `Completed`: the item waits at that due time,
       written in one transaction.
    8. A handler that keeps its transaction open over three heartbeat intervals keeps its lease and commits. While its
       transaction locks the item's row after an enqueue of its own key, a heartbeat returns at once, the claim neither
       renewed nor refused.
    9. A scoped item: no other item of its scope is claimed while the handler's transaction is open, and the next is
       claimed after the commit; after a throw, the retry's write frees the scope.
    10. The stop: a handler that throws on its token is rolled back and released, its attempt given back; one that
        returns `Completed` after the stop began commits; one that returns `Retry` after it is released, its attempt
        given back, and its row committed.
    11. The timeout: `Completed` after the attempt timeout commits while the fence holds; a throw after it is retried
        with the `TimeoutException`'s reason, the row absent.
    12. The handler reads its transaction's isolation: READ COMMITTED.
    13. With the option the outcome costs one statement in the handler's transaction, the handler's own statement not
        counted and the begin and the commit counted as the suite counts them; without it the counts are unchanged, and
        so are an idle worker's.
  - A handler that writes, commits and begins again, through the driver's API and in SQL, on each of the three
    databases, held by a test or a breaker's probe: the guide's limitation names each database where that write
    committed without the fence.
  - Hosting: the handler that `AddWorkWorker` resolves in a scope gets the item's transaction.
  - Sample `14-HandlerTransaction` (`WorkInOneTransaction`), on a worker without a host: the request's example. A
    coalescing queue `customer-totals` with `HandleInTransaction` recomputes a customer's total of orders into an
    application table, through an EF Core `DbContext` joined to `item.Transaction`. The sample saves orders and
    enqueues the customer in one transaction; the handler's first attempt writes the total and throws, and the sample
    prints that the total is not there; the second commits it with the completion, and the sample prints the total and
    that the item is gone.
  - Documents:
    - concept: D3, §7, rules 2 and 9 as approved; Terms, "Handler's transaction"; §4, begin a transaction for a handler
      and the fenced writes in it; §9, rules 5 and 9 also held by `HandlerTransactionConformance`;
    - `AGENTS.md`: principles 1, 2 and 10 as approved;
    - `docs/storage.md`: "Transactions" and "Statements" of the provider contract, `BeginTransactionAsync`, a fenced
      write in a given transaction and how it fails once the session left it, and per database the handler's
      transaction: its isolation, MySQL's temporary table of the session, the locks of an enqueue in it, and a deadlock
      of its outcome's write, a counted failure, where "A fenced write in a deadlock" leaves the item to its lease;
    - `docs/guide.md`: the row of `HandleInTransaction` among the queue's options; in "Before you start", the `Lanes` +
      1 connections of the pool per worker of such a queue; under Handlers a section on the handler's transaction, its
      guarantee in the words of decision 7: when to use it (short, frequent items whose work is writes to the store's
      database) and when not (long items, whose open transaction holds back PostgreSQL's vacuum, MySQL's purge and SQL
      Server's version store, and meets PostgreSQL's `idle_in_transaction_session_timeout`, a retry by case 5; effects
      outside the database; another database), the request's example in its three SQL forms, the handler of sample 14,
      the handler's rule, a write that throws as a counted failure, the rest of the design, EF Core's join;
      Limitations: "At least once" as reworded, the transaction open for the handler's length, a commit that fails with
      its pause and its lost wake, the lock order, the costs of an enqueue, `HandleDeadAsync` without a transaction, a
      database error that a handler swallows, per database, and a handler that commits and begins again, on each
      database where no check sees it;
    - `README.md`: a Status line, the "At least once" bullet in the words of decision 7, the samples table, Limitations;
    - the explanations `claim-lease-fence` ("At least once" and "No lock is held across a handler") and `architecture`
      (the operations), Markdown and HTML.
- **Breaker's targets, in order:**
  1. A stale holder's writes never commit, on each provider: the reclaim before the handler's first write, between its
     writes and the outcome, and racing the outcome's write; the new holder's writes and outcome commit.
  2. Both or neither: a failure at every step before the commit — the handler's statement, an enqueue, the outcome's
     write, a session that the server ended — commits nothing and records the attempt; a commit that fails leaves the
     item to its lease and runs it again.
  3. No deadlock and no stall: the heartbeat, claims of a scoped and an unscoped queue, deletes and reports beside open
     handler transactions, with an enqueue of the item's own key and of other keys, on many lanes, with the pool at
     `Lanes` + 1.
  4. Misuse that must neither let a stale holder's write pass the fence nor lose an item: a handler that commits, rolls
     back or disposes the transaction, commits and begins again on each database, runs a statement that commits
     implicitly, catches a deadlock, on MySQL or on SQL Server (1205), and goes on, swallows a failed enqueue, or raises
     the isolation.
  5. The stop and the attempt timeout while a handler's transaction is open.
  6. Nothing changes without the option: statements per item, an idle worker's counts, every existing conformance case.
- **Out of scope.** The wake (S2); the measurement's figures and the new explanation (S3); a transaction for
  `HandleDeadAsync`.

### S2 · A wake without an enqueue

**Track:** full · **Branch:** `epic-3/sprint-02-wake` · **Implementer:** Opus 5.5, `high` · **Needs:** S1 merged, and so
`v0.2.0` tagged.

- **Goal.** R8, with its documentation and sample.
- **Contract, public,** as the owner decided it; the documentation states each promise below.

  ```csharp
  public sealed class WorkClient
  {
      // Wakes the workers of a queue without an enqueue: sets the queue's signal on the key and in the group that
      // WorkTransaction.WakeAsync sets after an enqueue, so that one waiting worker of the queue, in any process that
      // reaches the same signal host, takes what is claimable, or the signal stays pending for the next that waits.
      //
      // Idempotent: a set while the signal is pending does nothing, so a second call, or one for a queue without work,
      // costs at most one claim and one look of one worker. No transaction and no enqueue: it sends no statement to the
      // database. It never waits for a connection: on a signal client that is not connected it completes at once with
      // Unavailable, and the set never reaches the host later; on a connected client it waits for the host's answer, at
      // most the client's DeadPeerTimeout; on the in-process side of a host it completes at once. For work that a process
      // which could not wake has committed, and to wake the queues again once the application's signal client is
      // connected again.
      //
      // Returns the SignalSetResult of the set: Applied with Groups, the number of live groups on the queue's key and
      // its ancestors, 1 while a worker of the queue listens anywhere in the deployment and 0 while none does; or
      // Unavailable when the host did not confirm the set: the client was not connected, or its connection was lost
      // before the host's answer, when the set may have taken effect.
      //
      // ArgumentNullException, thrown by the call: queue is null. Reported by the task: OperationCanceledException when
      // cancellationToken was cancelled, a token already cancelled setting nothing and a later one perhaps after the set
      // reached the host; ObjectDisposedException when the client's ISignals was disposed, before the set or while it
      // waited for the host's answer.
      public Task<SignalSetResult> WakeAsync(WorkQueue queue, CancellationToken cancellationToken = default);
  }
  ```

  - It reads `queue.SignalKey`, as `WorkTransaction.WakeAsync` does, through an async method, so that every failure but
    the argument error is reported by the task, as the remarks of `WorkClient` say.
  - No internal type and no change of the provider contract.
  - Documentation that changes with it: the summary and remarks of `WorkClient` (it also wakes a queue) and the remarks
    of `WorkQueue` on the queue's key (`WorkClient.WakeAsync` sets it too).
- **To read, besides the rules:** the explanation `waking`; the remarks of `ISignals.SetAsync`, `SignalSetResult` and
  `ISignals.StateChanged` of Moltaro.Signals 0.1.0; `docs/guide.md`, Deployment.
- **Acceptance.**
  - Tests in `Moltaro.Work.Tests`, beside those of `WorkTransaction.WakeAsync`, over an in-process `SignalHost`:
    1. With a waiting member of the queue's key in the group `moltaro.work`: `Applied`, 1 group, and that member is
       woken; with none, `Applied`, 0 groups. The key and the group are those that `WorkTransaction.WakeAsync` sets.
    2. Two calls while the signal is pending wake one member once.
    3. Over a `SignalClient` that is not started: `Unavailable`, completed at once.
    4. No call reaches the store.
    5. A `null` queue throws by the call; a cancelled token gives a cancelled task and sets nothing; disposed signals
       fault the task with `ObjectDisposedException`.
  - Conformance, a case of `WorkerConformance` on all three databases, the request's, in this order: the worker, with an
    idle bound of an hour, is started and waited for until it is idle, with `clock.WaitForTimersAsync(1, start +
    options.IdleBound, ct)`; an item is committed through a client whose signals are a `SignalClient` that is not
    connected, so that its wake reaches nobody; another client over the worker's signals calls `WakeAsync`, which
    reports `Applied` with 1 group, and the worker starts the item without a clock moved.
  - Sample `15-WakeWithoutEnqueue` (`WakingWithoutEnqueue`), on a worker without a host whose idle bound is an hour: a
    command-line tool, as a client over a `SignalClient` that is not started, enqueues a run of a queue `admin-jobs` and
    commits, and its own wake reaches no worker; the application's client then calls `WakeAsync`, prints its result, and
    the handler starts the run at once; the sample prints the time from the wake to the start.
  - Documents:
    - concept: rule 2 gains "An application may also wake a queue without an enqueue, for work that another process
      committed.";
    - `docs/guide.md`, Deployment, a section "Waking a queue without an enqueue" with the request's two cases: work
      written by another process, such as a command-line tool or an isolated child process without a signal connection,
      whose parent, once the child ended, wakes each queue the child may have written to; and the re-arm after a lost
      signal, where a process whose signal client is connected again, `StateChanged` with `Connected`, wakes each queue
      it enqueues into, because its sets while disconnected were lost. Each with its code from sample 15 or in a few
      lines, and what the result means. Limitations: "A lost wake costs up to an idle bound" names `WorkClient.WakeAsync`;
    - `README.md`: a Status line and the samples table;
    - the explanation `waking`, Markdown and HTML: a sentence that an application may wake a queue without an enqueue.
- **Breaker's targets, in order:**
  1. The wake reaches a waiting worker of its queue, in another process through a client, and never a worker of another
     queue, also of a name that begins with this one's.
  2. It never waits for a connection: a client not started, one that is reconnecting, one whose host dies during the
     call, which ends within `DeadPeerTimeout`.
  3. Many calls at once: one wake per pending signal, no statement to the database, and the worker's claims bounded by
     the existing rule of a wake for nothing.
  4. Its errors: disposed signals, a cancelled token, before and during the set.
- **Out of scope.** A wake of every queue at once; a change of `WorkTransaction.WakeAsync`.

### S2A · The next due times in the claim

**Track:** full · **Branch:** `epic-3/sprint-02a-next-due-times` · **Implementer:** Opus 5.5, `xhigh` · **Needs:** S2
merged, and so `v0.2.0` tagged. The owner approved the names on 6 December 2026 ([decision 11](#decisions-of-the-owner)).

- **Goal.** R11 ([decision 11](#decisions-of-the-owner), open question Q12): every claim also says how long until the
  queue's next waiting item falls due and whether a report of a dead item is due, from the same round trip and the
  claim's now.
  - A worker whose claim fills its lanes knows its next due time without a look, and hands it on at that time. No due
    time waits any more for a lane of a busy worker, or for another worker's idle bound, because only that worker knew
    of it: a retry's or a defer's due time that it wrote, or an item whose wake reached only it.
  - A worker that stops hands on a due time that it knows, so that time does not wait for another worker's idle bound
    either.
  - A report that only a busy worker's claim found takes its turn on the next lane of that worker that an attempt
    frees, not at its next look. Reports are not handed on, so until then it waits for that lane, or for another
    worker's look.
  - No command, round trip, option, log line or metric more; the schema stays at version 2.
- **Contract, public.** The provider contract, with the names the owner approved; the documentation states each
  promise below.

  ```csharp
  // The outcome of a claim: the claims it took, whether it found more to claim, when the queue's next waiting item
  // falls due, and whether a report of a dead item was due.
  //
  // UntilDue: the time from the database's now of the claim until the earliest waiting item of the queue that was not
  // due at that now falls due, by the database's clock; null when the queue has no such item. Longer than zero. It never
  // counts an item that was due at that now: one that the claim took, one beyond its count, which MoreClaimable then
  // says, or one that another transaction locks, whose end wakes a worker; nor the end of a lease. In a scoped queue it
  // leaves out a waiting item whose scope is held once the claim ended, the scopes that this claim took included, as
  // WorkNextDue.UntilClaimable does. An item that waits behind an earlier item of its scope is counted, so the time may
  // come before that item can be claimed. It is read without a lock and waits for no transaction, and another claim or
  // write may change the queue at once.
  //
  // ReportDue: whether a pending report of a dead item of the queue was due at the database's now of the claim, a stale
  // one and one that another transaction locks included, as a WorkNextDue.UntilReport of zero says. A report due later,
  // such as one whose take's lease has not ended, is not counted. Read without a lock.
  //
  // Remarks: a default value has no list, which no claim returns. (Claims and MoreClaimable keep their documentation.)
  public readonly record struct WorkClaimResult(
      IReadOnlyList<WorkClaim> Claims,
      bool MoreClaimable,
      TimeSpan? UntilDue,
      bool ReportDue);

  public interface IWorkStore
  {
      // Unchanged signature. <returns> names the two new values "as WorkClaimResult describes". The remarks gain a
      // paragraph after the one on MoreClaimable:
      //
      // In the same round trip the claim also reads, without a lock, how long until the queue's next waiting item falls
      // due and whether one of its reports is due, as UntilDue and ReportDue say, so that a worker whose claim filled its
      // lanes knows its next due time and a due report with no round trip more. It reads both from the now at which it
      // chose its items, so that no item falls due between what it took and what it says comes next; a claim that found
      // nothing to claim may read them at a later now of the same round trip. Neither read waits for a transaction.
      Task<WorkClaimResult> ClaimAsync(WorkQueue queue, int count, TimeSpan lease, CancellationToken cancellationToken);
  }
  ```

  - No new type, outcome, option, log line or metric. `GetNextDueAsync` and `WorkNextDue` are unchanged.
  - Documentation that changes with it: the remarks of `WorkWorker.RunAsync`, as "Documents" says.
  - In the contract commit the three providers and `HandOutWorkStore` pass `UntilDue: null, ReportDue: false`. The
    worker still calls `Claimed(sentAt)`, and the cases below that need the values are skipped with `SkipReason` in the
    tests commit. The values are a result, not an entry point that can throw, and `null` and `false` leave the worker
    exactly as it is today.
- **Contract, internal,** in `Moltaro.Work.Policy`, tested in folder `Policy`. It replaces `Claimed(DateTimeOffset
  sentAt)`, which the implementation commit removes; in the contract commit it throws `NotSupportedException`.

  ```csharp
  // A claim whose answer came at now, by the client's clock after the answer, found the time until the queue's next
  // waiting item falls due, or none, and whether a report was due. The claimable time becomes now plus untilDue, or
  // none, in place of the one known: the claim took that one, found it beyond its count, or found it gone. It comes
  // from no look, so LookReturnedZero is cleared. When reportDue, ReportAt becomes now unless it is reached already,
  // and AfterEmptyTake is cleared with it: a report time that is reached stays as it is, so a locked report that an
  // empty take made count as none still counts as none.
  public WaitState Claimed(DateTimeOffset now, TimeSpan? untilDue, bool reportDue);
  ```

  - The header comment of `WaitState` says it for `ClaimableAt` ("or the claim's now plus its next due time, after a
    claim"; "the hand-on for it spends it"), `ReportAt` and `LookReturnedZero`.
  - `WorkWorker.ClaimAsync` reads the client's now after the claim's answer and calls `Claimed(now, claimed.UntilDue,
    claimed.ReportDue)` where it calls `Claimed(sentAt)` today. The now after the answer makes no deadline earlier than
    the database's due time, as `LookAsync` does for a look.
  - The stop hands on once when an attempt ended since the last claim, as today, or when the worker knows a claimable
    time: `if (_endedSincePass || _wait.ClaimableAt is not null)`, with the comment of `_endedSincePass`.
- **The design.**
  - **What the claim counts, and why.** Only waiting items not due at the claim's now.
    - A due item that the claim did not take is either beyond its count, which `MoreClaimable` hands on at once, or
      locked by another transaction, whose commit wakes a worker; the rule is held by
      `WorkerConformance.A_due_item_locked_by_an_open_transaction_costs_no_statement_until_that_transaction_ends`.
      Counting it would hand on at once after every claim.
    - A lease end is left out. Heartbeats move it, so a busy worker would hand on at every running lease's end. An
      ended lease is claimed by the next claim of any worker and counted by every look.
  - **The scope filter is the look's.** An unscoped queue counts every waiting item, one with a scope too, as its claim
    does. A scoped queue leaves out an item whose scope has a row once the claim ended, the scopes that this claim took
    included, and nothing else.
    - An item that waits behind a due item of its scope that the claim did not take is counted. The claim may not
      have taken it because a transaction locks that item, because another claim takes it at the same moment, or
      because it lies beyond the claim's count, which `MoreClaimable` hands on. Its time is handed on once when
      reached, and the woken worker's claim and look find nothing, besides what that due item costs already.
    - The busy worker's next claim does not count that item again, because it is then due, so this cannot spin.
    - The read stops at the first item that passes, so it is bounded like the look's. The claim's exact filter, no
      earlier waiting item of the scope, would make it read every later item of every scope that has a due backlog,
      the case of a busy scoped queue, so it is not used.
  - **PostgreSQL,** in the claim's one statement, from its snapshot and `statement_timestamp()`.
    - A CTE of one row reads `until_due`: microseconds, rounded up as the look's, from the waiting index past now,
      `ORDER BY due_at LIMIT 1`, so that no statistics make it read every entry.
    - The same CTE reads `report_due`: the earliest `due_at` of the queue's pending reports through
      `moltaro_work_report_due` (one entry), at or before now.
    - The final `SELECT` reads `FROM` that row `LEFT JOIN claimed ON true`, so a claim that takes nothing returns one
      row with no claim, and every row carries both values.
    - The scoped claim's read also leaves out the scopes of `taken`, a CTE of the same statement, because its snapshot
      does not see this claim's scope rows. A held item claimed again has its scope row already.
    - A scope row that a concurrent claim inserted after the snapshot is not seen, so its items may be counted, which
      costs one hand-on for nothing, as "A due time learned before its scope became held" costs today.
    - `SET LOCAL jit = off` covers the scoped claim's new read too.
  - **SQL Server,** in the batch's last `SELECT`, from `@now`, after the scope rows and the update, so that the hold
    check sees the scopes this claim took.
    - That `SELECT` reads the claims `FROM` a one-row derived table of the two values `LEFT JOIN @claimed`, as
      PostgreSQL's does, so a claim that takes nothing returns one row. No statement is added to the batch.
    - The two subqueries are evaluated once, on the one-row side, not once per row of `@claimed`.
    - Its reads take the hints of the look: the filtered waiting index, `TOP (1) … ORDER BY due_at`, and `FORCESEEK` on
      the scope rows.
    - They read row versions under `READ_COMMITTED_SNAPSHOT ON`, which `CheckDatabaseAsync` requires, so they wait for
      no lock.
    - Each statement of the batch reads its own snapshot: an item that commits between them comes with its own wake,
      or with the `DueAgain` of the worker that wrote it, as today.
  - **MySQL,** in the claim's command, with no user variable, which MySqlConnector refuses unless the application's
    connection string sets `AllowUserVariables` (exception X4).
    - Each statement of the command has its own `UTC_TIMESTAMP(6)`, evaluated once at the statement's start. So an item
      that fell due between the lock statement and the last `SELECT` would be neither claimed nor counted, and
      `Claimed` would then replace the time the worker knew.
    - The lock statement therefore writes its own now into the `at` column of each candidate that it inserts into
      `moltaro_work_step`, a column the claim leaves empty today: `UTC_TIMESTAMP(6)` in the select list of each part of
      its `UNION ALL`, one instant for the whole statement. Its conditions, forced indexes and order of conditions do
      not change, so it locks what it locked before.
    - The command's last `SELECT`, which today counts the candidates, reads `COUNT(*)` and `COALESCE(MAX(at),
      UTC_TIMESTAMP(6))` once, from a derived table over `moltaro_work_step`; error 1137 allows the temporary table
      once per statement. Beside them, from that row, a scalar subquery reads the forced waiting index on `queue`,
      `state` 1 and `due_at` after that now, with the hold check of a scoped queue in its condition, ordered by
      `due_at` with `LIMIT 1`. The hold check takes the look's `NO_SEMIJOIN()`, so that no antijoin plan joins the
      scope rows of the whole queue.
    - It reads the earliest pending report's `due_at` (one entry of `moltaro_work_report_due`) and compares it with
      that now. Without a report, `report_due` is false.
    - It reads after `HoldScopesSql` and the update, as consistent reads, which lock nothing at READ COMMITTED.
    - A derived table of one aggregated row is materialized while the statement is optimized and read as a constant
      table, so the subquery's outer reference is a column of a constant table: MySQL inlines the claim's now, and the
      read is a range of the waiting index from that now, in the index's order, which stops at its first entry that
      passes. `EXPLAIN` on MySQL 8.4.13 showed it: the derived table `system`, a range from the literal now, and no
      entry read past the first before 100,000 items due later. `StaleStatisticsTests` holds it (Acceptance).
    - A `LEFT JOIN` of the waiting index to that row, ordered by `due_at` with `LIMIT 1`, which this plan first named,
      is not used: MySQL plans it as the same range followed by a filesort, so each claim reads every waiting item due
      after its now, 100,001 index entries before 100,000 such items, and in a scoped queue a seek of the scope rows
      for each. Ordering by the index's whole prefix or an `ORDER_INDEX` hint keeps the sort, and a `LATERAL` join
      walks the range as well.
    - A claim that locked no candidate has no row with a now, and takes the last statement's own now. That claim took
      fewer than its count, so a look follows and replaces both values.
    - The command keeps its statements.
  - **The worker.** The claim's values reach the wait through `Claimed`; nothing else in the loop changes but the stop.
    - A claim that took fewer than its count is followed by a look, as today, which replaces both values.
    - A claim that filled the lanes leaves the claimable time it found. With no lane free, `GetDeadline` makes it a
      *HandOn* deadline, whose timer hands on once (`HandOnReached`), and the next claim of a freed lane finds the
      next. With a free lane, it is a *Claimable* deadline within the idle bound, as a look's is.
    - A retry or a defer written after the claim takes the earlier time (`DueAgain`), as today. The loop awaits the
      claim, so the `DueAgain` of a write is applied either before the claim is sent, which then reads the committed
      item, or after `Claimed`.
  - **Reports keep Epic 2 S3's turns.** `ReportDue` only makes a report time known; it changes no rule of the turns.
    - A lane that an attempt frees takes first once a report is due (`TakesFirst`), so a report that a claim found is
      taken on the next lane of that worker that an attempt frees. A lane that a report frees still claims or looks
      first.
    - A take that filled its lanes leaves the report time, and one that took fewer spends it, as today. A claim that
      finds the report still due sets it again; one that finds it taken, due at its lease's end, does not.
    - `AfterEmptyTake` keeps a locked report counting as none, because a reached report time is kept as it is.
    - A report that the worker did not know of counts at once, also at the instant of the last look, which a clock
      that the tests do not move gives.
  - **The stop.** A stopping worker claims nothing, so a due time that it alone knows is handed on at its stop, also
    with no attempt ended. An example is a delayed item whose wake reached only it, common in a rolling deployment. A
    hand-on for nothing costs another worker one claim and one look, once per stop. A worker that knows no due time
    sets nothing, as today.
  - **Kept limitations.**
    - A lost wake, also a lost hand-on, costs up to an idle bound: the guide's existing limitation.
    - A worker that dies knowing a due time leaves it to the other workers' looks, within rule 3's bound.
    - A report that only a busy worker's claim found waits for a lane of that worker, or for another worker's look at
      its idle bound: reports are not handed on (Out of scope).
    - A due report beside one that the worker counts as none after an empty take waits with it for the idle bound, as
      today.
- **"No added statement", honestly.** The suite counts a command or a batch as one statement, and BEGIN and COMMIT as
  none (`StatementCount`, `docs/storage.md`, "Statements").
  - By that rule a claim stays one statement on all three databases, and no count of the suite changes.
  - A command is one round trip on each driver, so the round trips do not change either. The owner's "no added round
    trip" holds everywhere.
  - On the servers nothing is added either:
    - PostgreSQL runs the same one statement;
    - SQL Server's batch runs the same statements, its last `SELECT` reading two values more;
    - MySQL's command runs the same statements, its lock statement writing one column more and its last `SELECT`
      reading two values more.
  - What the claim does add is reads, named below.
- **What it costs the database while a queue is busy.**
  - **Per claim, unscoped,** two index entries more, without a lock: the first entry of the waiting index after the
    claim's now, and the first entry of the queue's pending reports. On MySQL the lock statement also writes its now
    into the rows it inserts.
  - **Per claim, in a busy scoped queue,** the same two entries, plus one waiting entry and one seek of the scope rows
    for each later waiting item of a held scope that falls due before the first item of a free scope. On PostgreSQL the
    scopes this claim takes count among the held ones, checked against `taken`. The held scopes are those that
    attempts run, at most the lanes of the queue's workers, so a claim reads past only their later items. A scope that
    is held with many items due later costs each claim that walk, as it costs each look today, and the guide's
    limitation on a crowded scope says so.
  - **No index more,** no schema change.
  - **A due time that a claim found** is handed on once, at that time, while no lane is free: a set, no statement.
    - When another worker took the item first, it costs the woken worker a claim and a look, a wake for nothing.
    - Several busy workers that each found the time each hand it on, and a set while the signal is pending does
      nothing, so at most one wake for nothing per busy worker that found it.
    - An item behind a due item of its scope that the claim did not take, because a transaction locks it, another
      claim takes it or it lies beyond the claim's count, costs the same once, as the design says.
  - **Reports.**
    - A report that a claim says is due, and that another worker then takes first, costs one take that finds nothing.
    - While a transaction keeps a due report locked, each claim says it is due. A worker whose claims keep filling its
      lanes then sends a take that finds nothing on each lane that an attempt frees, until that transaction ends; today
      a busy worker pays that once per look. Such a lock is rare: takes, completions and give-ups hold a report's row
      for one statement.
  - **Stale reports.** A busy worker's claims now say they are due, so its takes on the lanes that attempts free delete
    them too, up to the free lanes per take: a busy queue drains such a backlog faster than an idle one.
- **Edits that state nothing new.**
  - The two new arguments of `WorkClaimResult` in the three providers and in `HandOutWorkStore`: `null` and `false` in
    the contract commit.
  - The parameter `sentAt` that `Claimed` no longer takes.
  - In the implementation commit `HandOutWorkStore` says `UntilDue: null`, as its look says nothing falls due later. It
    says `ReportDue` when a pending report is due by `Clock`, as its look's `UntilReport` of zero does, and its header
    comment says so.
  - A worker test over the doubles whose observed order changes with this is changed only with the coordinator's
    agreement, and the commit says why. The planner found none. Three of `DeadReportTests` add their reports with
    `AddReport`, but nothing is claimable there, so a look follows each claim.
- **To read, besides the rules:**
  - decision 11 and open question Q12, with the failing probes of Epic 2's S1 breaker and S3 breaker (round 3) that Q12
    records;
  - exception X4;
  - the explanation `waking`;
  - in `docs/storage.md`, the claim's paragraphs, the scoped claim and "What waiting costs";
  - the remarks of `WorkWorker.RunAsync`;
  - the comments of each provider's `ClaimSql`, `ClaimScopedSql` and `NextDueSql`, and MySQL's `Step` and `Claimed`;
  - `StaleStatisticsTests`;
  - the cases `WorkerConformance.A_due_time_reached_while_the_lanes_of_a_worker_are_busy_wakes_another_member_once`,
    `DeferConformance.A_deferred_item_whose_workers_one_lane_another_item_keeps_busy_wakes_another_member_at_its_due_time_once`
    and `DeadReportsConformance.On_one_lane_due_reports_and_claimable_items_take_turns`, the models of the cases below.
- **Acceptance.**
  - **Conventions.** The worker cases count time in heartbeat intervals (10 seconds by default), written "2 heartbeats";
    the claim cases count it in seconds. Clocks are moved one heartbeat at a time with
    `ConformanceDatabase.MoveClockAsync` and the fake clock, as the models do. The idle bound is an hour where a case
    waits. MySQL runs on CI's connection string, which does not set `AllowUserVariables`.
  - **`Policy`, `WaitStateTests`:**
    1. `A_claim_makes_the_next_due_time_it_found_the_claimable_time_in_place_of_the_one_known`. A reached time and a
       claim that found none leave the idle bound with a free lane. A time 30 s away that the claim also found stays.
       A known time 30 s away and a claim that found 50 s give 50 s. None known and a claim that found 40 s give 40 s.
       It replaces the committed `A_claim_spends_a_claimable_time_it_reached_and_no_later_one` and keeps its two
       assertions, with the claim's answer as input. The commit says why: the claim now says the next due time.
    2. `The_next_due_time_of_a_claim_is_not_a_look_that_returned_zero`: after a look that returned zero, a claim
       clears `LookReturnedZero`.
    3. `Without_a_free_lane_the_worker_hands_on_once_at_the_next_due_time_its_claim_found`: *HandOn* at the claim's
       now plus its time; after `HandOnReached`, no deadline.
    4. `A_retry_or_a_defer_after_a_claim_makes_the_claimable_time_the_earlier_of_the_two`.
    5. `A_claim_that_found_a_due_report_makes_a_lane_that_an_attempt_frees_take_first_and_one_that_a_report_frees_not`.
    6. `A_claim_that_found_a_due_report_keeps_a_reached_report_time_that_an_empty_take_made_count_as_none`.
    7. `A_due_report_that_a_claim_found_and_the_worker_did_not_know_counts_also_at_the_instant_of_the_last_look`.
    8. `A_claim_that_found_no_due_report_leaves_the_report_time`.
    - The committed `A_claim_at_the_due_time_of_a_retry_or_a_defer_does_not_follow_a_look_that_returned_zero` sets up
      its state with `LookAt(Now, TimeSpan.Zero).HandOnReached()` in place of `Claimed(Now)`, its assertions unchanged.
      The commit says why. The header comment of `WaitStateTests` says what a claim now does.
  - **Conformance of the claim,** on all three databases. Each case fails today, because the values are absent.
    1. `ClaimsConformance.A_claim_says_how_long_until_the_earliest_waiting_item_that_was_not_due_falls_due`: `a` and
       `b` are due now, `c` in 30 s and `d` in 60 s.
       - A claim of 1 takes `a`, reports more claimable, and says between 20 and 30 s.
       - A claim of 5 takes `b` and says the same.
       - After 30 s a claim takes `c` and says between 20 and 30 s.
       - After 60 s a claim takes `d` and says none.
       - A claim of the empty queue says none.
       - With nothing waiting and an item held by a claim whose lease runs, a claim says none.
    2. `ClaimsConformance.A_claim_counts_no_due_item_that_an_open_transaction_locks_and_waits_for_no_lock`: `a` is due
       now and locked by an open transaction's enqueue of its key, and `b` is due in 30 s and locked the same way by
       another. The claim returns before either transaction ends, takes nothing, reports more claimable `false`, and
       says between 20 and 30 s.
    3. `ScopesConformance.A_scoped_claim_counts_no_item_of_a_held_scope_or_of_a_scope_it_took`:
       - scope `s1` holds `x`, due now, and `y`, due in 20 s;
       - scope `s2` is held by an earlier claim, and its item `h` waits, due in 10 s;
       - scope `s3` holds `z`, due in 40 s.

       A claim of 5 takes `x` and says between 30 and 40 s. Without the hold check it would say 10 s, and without the
       claim's own scopes, 20 s.
    4. `DeadReportsConformance.A_claim_says_whether_a_report_of_its_queue_was_due`:
       - with none pending, `false`;
       - after a give-up through the store, `true`, and `false` for a claim of another queue;
       - after a take of that report, `false`;
       - after its lease ended, `true`;
       - after the item's requeue, which leaves the report stale, `true`;
       - while an open transaction locks the report, `true`, without waiting.
  - **MySQL, `StaleStatisticsTests`:**
    1. `A_claim_behind_a_burst_of_due_items_that_the_statistics_predate_reads_its_next_due_time_from_its_now`: a claim of
       1 behind 100,000 due items and before 100,000 items due later says the time of the first of them. The later
       items make the case fail with the `LEFT JOIN` that the design does not use, whose sort reads them all. The case
       tells a range from the claim's now apart from a walk of either burst, for example by the `ROWS_EXAMINED` of the
       command's last statement in
       `performance_schema.events_statements_history`. That needs the test's database user to have `SELECT` on
       `performance_schema`. The test finds the thread of the store's pooled connection, for example by the statement
       text. The history keeps 10 statements per thread, enough for the 8 of a scoped claim if nothing else runs on that
       thread in between. Where CI's user lacks the right, the case uses the look's wall-clock bound, as case 2 does.
    2. `A_scoped_claim_behind_many_later_items_of_held_scopes_that_the_statistics_predate_ends_within_a_second`: as the
       look's case behind many held scopes.
  - **Conformance of the worker,** on all three databases. Each case fails today.
    1. `WorkerConformance.A_later_due_time_that_a_claim_filling_the_lanes_leaves_is_handed_on_at_that_time_once`, an
       item whose wake reached only one worker.
       - One worker with one lane, idle. `invoice-a`, due in 2 heartbeats, and `invoice-b`, due in 4, are committed and
         woken while it alone waits, so it claims nothing and looks. Then a member joins the queue's key in the group
         `moltaro.work`.
       - At 2 heartbeats the worker claims `invoice-a`, whose handler holds the lane.
       - The member is not woken before 4 heartbeats. It is woken at 4 with one set, and the next heartbeat sets the key
         no more.
       - From its claim to the hand-on the worker sends no statement but its heartbeats.
       - Today its claim spends its one known time.
    2. `WorkerConformance.A_worker_that_a_hand_on_woke_and_whose_claim_fills_its_lanes_hands_on_the_next_due_time`.
       - Worker 2, with one lane, is idle. Through a client whose signals do not reach the host (as in S2's case),
         `invoice-busy` due now, `invoice-a` due in 2 heartbeats and `invoice-b` due in 4 are committed.
       - Worker 1, with one lane, starts and takes `invoice-busy`, whose handler holds its lane.
       - At 2 heartbeats worker 1 hands on, and worker 2 claims `invoice-a`, whose handler holds its lane. Then a member
         joins, and at 4 heartbeats it is woken once, by worker 2.
       - Today worker 1 knows no time after a first claim that filled its lane.
    3. `RetriesConformance.A_retried_item_due_after_an_item_that_fills_the_one_lane_wakes_another_member_at_its_due_time_once`:
       one lane, and the queue's first retry delay is 4 heartbeats. `invoice-failing`, due now, throws once, and
       `invoice-later`, due in 2 heartbeats, holds the lane. A member has joined. It is woken at 4 heartbeats with one
       set, and not before.
    4. `DeferConformance.A_deferred_item_due_after_an_item_that_fills_the_one_lane_wakes_another_member_at_its_due_time_once`:
       the same with `invoice-deferring`, which defers by 4 heartbeats. This is Epic 2 S1's probe.
    5. `DeadReportsConformance.A_report_due_when_the_worker_starts_takes_its_turn_after_the_first_item_while_claims_keep_the_one_lane_full`:
       one lane, three items due, and a pending report written before the start by another store's give-up. The calls
       come in the order item 1, the report, item 2, item 3, with no clock moved. Today the report comes after item 3.
       This is Epic 2 S3's probe of round 3.
    6. `DeadReportsConformance.A_report_that_another_store_leaves_while_claims_keep_the_one_lane_full_takes_its_turn_after_the_next_item`:
       the same, with the report written by another store's give-up while item 1 runs. The order is item 1, item 2, the
       report, item 3.
    7. `WorkerConformance.A_worker_that_stops_before_a_due_time_that_only_it_knows_hands_that_time_on_and_one_that_knows_none_sets_nothing`:
       - One worker, idle. `invoice-later`, due in 2 heartbeats, is committed and woken while it alone waits. A member
         joins, the worker is stopped, and the member is woken once.
       - A second worker, of another queue that is empty, has no attempt ended and knows no due time. It is stopped,
         and the set count of its queue's key is unchanged once its run has ended.
  - **Counts.** These stay as they are:
    - `ClaimsConformance.A_batch_costs_one_statement_for_its_claim_one_for_its_heartbeat_and_one_for_each_completion`;
    - `ScopesConformance.A_scoped_claim_of_a_batch_costs_one_statement_and_each_write_that_ends_a_hold_one`;
    - `WorkerConformance.An_idle_worker_sends_no_statement_before_its_idle_bound_and_one_then`;
    - the two counts of a locked report in `DeadReportsConformance`, which the planner and the reviewer traced through
      the new `Claimed`: 5 and 2 statements.

    Every other existing case passes unchanged; one that does not goes to the coordinator.
- **Documents.**
  - **Concept.**
    - §4: "claim a batch;" becomes "claim a batch, and say in the same round trip, from the claim's now, when the
      queue's next waiting item falls due and whether a report is due;".
    - §9, in the "Held by" column: rule 3 adds "`WorkerConformance`: a due time that a claim which fills the lanes
      leaves is handed on at that time once, also by a worker that a hand-on woke and by one that stops;
      `RetriesConformance` and `DeferConformance`: so is a retry's or a defer's due after an item that fills the lane;
      `ClaimsConformance` and `ScopesConformance`: a claim says the next due time". Rule 13 adds
      "`DeadReportsConformance`: a claim says whether a report is due, and such a report takes its turn on the next
      lane that an attempt frees".
    - No rule or decision changes.
  - **`docs/guide.md`.**
    - The limitation "A due time can wait for an idle bound" goes.
    - "A report that a worker learned of from no look waits for its next look" becomes "**A report that only a busy
      worker's claim found waits for a lane of that worker,** or for another worker's look at its idle bound."
    - "A scoped claim reads past a crowded scope" adds: "and its next due time reads each later item of a held scope
      that falls due before the first item of a free scope."
    - "Reporting a dead item": "The worker knows of the report of its own give-up, of one its look found and of one due
      when a claim of it was sent; the limitations say when a report waits for a lane, and how reports whose calls run
      to the end of their lease slow the queue."
    - The technical writer reads "A backlog of stale reports drains slowly" and "A hanging report slows its queue"
      against the new behavior.
  - **`docs/storage.md`.**
    - The claim's paragraph: its next due time and its report, read in the same round trip from the claim's now, with
      the look's scope filter and the scopes the claim took, without a lock.
    - The scoped claim's paragraph: the next due time's walk past later items of held scopes.
    - "What waiting costs": a bullet for the hand-on of a due time that a claim found, including an item behind a due
      item of its scope that the claim did not take, because a transaction locks it, another claim takes it or it lies
      beyond the claim's count; the Reports bullet without "learned of from no look", with the costs above; the stop's
      hand-on.
    - MySQL's section: the claim's one now, written by its lock statement and read by its last `SELECT`, without a
      user variable.
  - **The explanation `waking`,** Markdown and HTML, saying the same:
    - "The parts", Claim: "and says whether more is claimable, how long until the next waiting item falls due, and
      whether a report is due"; Wait state: "the times that look or a claim found";
    - step 4: the claim's answer keeps 10:01:40, held by the new test 1;
    - step 6: the claim finds no later due time;
    - step 8 without the limitation, with its new cases;
    - step 12 without "learned of from no look", with its new cases and the report that waits for a lane;
    - "What an application can rely on": the two bullets as the guide now says it.

    No new step; the animation's states stay.
  - **The remarks of `WorkWorker.RunAsync`.**
    - The paragraph on handing on loses "A worker remembers one claimable time … another worker's idle bound." and
      says: "Each claim also says how long until the queue's next waiting item falls due, so a worker whose claim fills
      its lanes knows that time without a look and hands it on at that time while no lane is free: that of a retry or a
      defer it wrote, of an item whose wake reached only it, or of one that another process wrote."
    - The stop's hand-on adds "or when it knows a time at which an item falls due".
    - The paragraph on reports says: "it knows of the report of its own give-up, of one its look found and of one due
      when a claim of it was sent, so a report due when it starts or left by another worker takes its turn on the first
      lane that an attempt frees after its next claim or look."
  - **`docs/work/open-questions.md`:** Q12 moves to "Answered": "6 December 2026, by the owner: yes, before 0.3.0. A
    claim also says how long until the queue's next waiting item falls due and whether a report is due, in the same
    round trip, so that a worker whose claim fills its lanes hands its next due time on and takes a due report on its
    next freed lane; a stopping worker hands on a due time that it knows. The rule lives in `WorkClaimResult`,
    `IWorkStore.ClaimAsync`, the remarks of `WorkWorker.RunAsync` and `docs/storage.md`, 'What waiting costs'."
  - **No sample:** an application uses nothing new. `README.md` states no such limitation; S4 compares it.
- **Breaker's targets, in order:**
  1. No due time is left to no one while a worker is busy or stops. The routes: a later item, a retry, a defer, a wake
     that reached one worker, the hand-on route with two and three busy workers, a scoped queue (a held scope, a scope
     the claim took, a scope row of a concurrent claim), and on MySQL an item that falls due between the statements of
     the claim.
  2. Nothing costs more while nothing is due:
     - no hand-on and no claim for a due item that a transaction locks;
     - no deadline before the database's due time;
     - an idle worker's statements and every claim's count unchanged;
     - at most one wake for nothing per busy worker that found a time;
     - one, and no more, for an item behind a locked due item of its scope;
     - none at the stop of a worker that knows no due time.
  3. Reports: a report due at the start, or left by another worker, is taken on the next lane that an attempt frees
     after a claim saw it. The turns of reports and items hold. A locked report and stale reports cost no more than
     stated.
  4. The claim's reads never wait and lock nothing, with open transactions on items, scope rows and reports, on each
     database. MySQL's lock statement locks what it locked before. On MySQL every claim runs on a connection string
     without `AllowUserVariables`.
  5. The cost of the claim's read in a busy scoped queue, under stale statistics, on each database: held scopes with
     many later items, scopes with a due backlog, and the claim's own scopes on PostgreSQL.
  6. Unchanged guarantees: never two holders, the fence, the idle bound, retention, a scope serialized.
- **Out of scope.**
  - A hand-on of reports: a report needs a free lane, and a worker that has one waits for the report time it knows.
  - A lease end in the claim.
  - The claim's exact scope filter (design).
  - The look after a claim that took fewer, which stays.
  - The gauges, which a look still reports.
  - Any change of the schema, which stays at version 2.
  - A new option.

### S3 · The measurement and the explanation

**Track:** light · **Branch:** `epic-3/sprint-03-measurement-and-explanation` · **Author:** Opus 5.5, `high`, with a
reviewer and a technical writer · **Needs:** S2A merged, and so `v0.2.0` tagged before its merge.

- **Goal.** R9, and the explanation of the handler's transaction as a main case, animated.
- **The measurement,** in `src/Moltaro.Work.Measurements`, per provider, for the request's example: a coalescing queue
  whose handler updates one row of an application table, 5,000 items drained by one worker of 20 lanes, once with the
  option off, the handler opening a connection of the same data source and a transaction of its own, and once on. It
  counts on the client, per item: the connections opened, by a data source that wraps the provider's; the commands, as
  the conformance suite counts them; the store's begins and commits, by a decorator of `IWorkStore` counting each
  operation, times the begins and commits per operation that `docs/storage.md`, "Statements", states, the worker's
  commit included; the handler's own, by the handler; the items per second. Server counters are a cross-check only.
  It runs on S2A's claim, the release's, which reads the next due times in the same round trip.
- **README** shows, per database, off and on: connections, round trips, statements and commits per item, and items per
  second. It states each driver's rule by which the round trips follow from the counts: Npgsql sends its BEGIN with the
  next command; SqlClient and MySqlConnector send a begin and a commit as requests of their own; a command is one round
  trip, whatever its statements. The guide's section links them.
- **The explanation** `docs/explanations/handler-transaction.md` and `.html`, "How a handler's writes commit with its
  item", named here as a main case: the HTML is animated, plays on its own, and steps with a caption each, as
  `claim-lease-fence.html` does. Its steps:
  1. Two transactions, today: the handler's BEGIN, UPDATE and COMMIT, the store's BEGIN, fenced DELETE and COMMIT, and a
     crash between the commits, which runs the work again (the case of a worker that dies holding an item).
  2. One transaction: BEGIN, the handler's UPDATE, the fenced DELETE, COMMIT.
  3. A stale holder: A claims with fence 1 and its lease ends; B claims with fence 2; A's UPDATE, then its fenced
     DELETE with fence 1 finds nothing, and A rolls back; B's transaction commits.
  4. A handler that throws: the rollback, then the retry written in a transaction of the store's own.

  Each step names the conformance case that holds it. `README.md`'s Documentation list and `docs/README.md` gain it.
- **Out of scope.** Any change of behavior.

### S3R · The architect's list of Epic 3

**Track:** refactoring · **Branch:** `epic-3/sprint-03r-architects-list` · **Refactorer:** Opus 5.5, `xhigh`, raised by
the planner because entry 1 states how the fenced writes of the provider contract fail, in the zone of fencing ·
**Needs:** S3 merged.

- **The review** read `1768fff`, S3's head, whose code `main` holds unchanged at `e3e1b95`. It returned two entries, one
  question and notes for S4, which S4's "To read" lists. The planner and the coordinator went through them on 6 December
  2026:
  - **Entry 1, how a store reports an ended transaction:** taken. A text of the contract that disagrees with the code is
    what the architect is asked to find ([process](process.md#the-architects-review), "What it asks"), and this one is
    the public XML documentation of 0.3.0. The code is right against S1's design, "A transaction that the session left":
    the write fails, sends nothing and changes no row, and the attempt is counted, or refused when the lease was
    reclaimed. That stays as it is; only the text that describes it changes.
  - **Entry 2, the two recorders of `HandOutWorkStore` beside `Writes`:** taken. A redundant model in test support.
  - **The question, naming `ReportAt <= LookedAt` (Epic 2's entry 4):** refused again, for another reason. Epic 2
    refused it because no sprint of Epic 3 changed the wait, and S2A did. But the comparison is still one expression in
    three places, each beside its comment and under a test: the worker's `takeAfterZeroLook` in
    `WorkWorker.RunPassesAsync`, `WaitState.IsReportDue` and `WaitState.GetDeadline`. A named member would add one to
    `WaitState` and remove none of the three, nor the rule that they state: a report time reached at the last look
    counts as none after an empty take. S2A's `Claimed` may set `ReportAt` to the claim's now, so `takeAfterZeroLook`
    also holds for a report time that a claim set at the instant of the last look, with the clock unmoved. A take that
    then finds nothing is followed by a look with `AfterEmptyTake`, as after a look that said zero, so a report that
    another transaction locks waits for the idle bound, as the guide states, with one take and one look fewer than
    through a look that says zero first. No guarantee depends on it, and a name would not change it. A later
    architect's review may raise it again when a sprint changes what `AfterEmptyTake` means.
- **KISS** (`AGENTS.md`, "Keep It Simple") holds here as everywhere. A change that makes the code larger, more abstract
  or more general than today's case needs is not a refactoring.
- **Entries**, each its own commit, with the build and every test green after it, and no change of behavior, public
  member or assertion; no test is removed.
  1. **How a store reports an ended transaction, said as the stores do it.**
     - *Place.* `src/Moltaro.Work/IWorkStore.cs`: the type's remarks, the paragraph on a write that ends a hold, and the
       `<exception cref="ArgumentException">` of `CompleteAsync`, `RetryAsync`, `GiveUpAsync` and `ReleaseAsync`.
       `src/Moltaro.Work.MySql/MySqlWorkStore.cs`: the message and the comment of `WriteHeldAsync`. `docs/storage.md`:
       PostgreSQL's "The handler's transaction".
     - *What is wrong.* The remarks say that the SQL Server store reports an ended transaction by the call, and the
       PostgreSQL and MySQL stores through the task. But MySqlConnector sets a transaction's `Connection` to null at a
       commit, a rollback or a dispose through its API, so the MySQL store refuses such a transaction by the call with
       `ArgumentException`, whose message says only that the connection is not one of MySqlConnector, and the worker
       keeps that message as the attempt's reason. Npgsql 10.0.0's `NpgsqlTransaction.Connection` throws
       `ObjectDisposedException` after a dispose, so the PostgreSQL store's check throws it by the call, where
       `docs/storage.md` says that Npgsql refuses the write with an `InvalidOperationException`. The core relies on
       both facts already, in `WorkTransaction.EnqueueAsync`.
     - *Simpler form.* No code shape changes:
       - The remarks, in place of the sentence "A provider reports that by the call, … a `MySqlException` on MySQL.":
         "A provider reports that by the call where the transaction object shows that it ended: with
         `ArgumentException`, as the SQL Server store does, and the MySQL store after a commit, a rollback or a dispose
         through MySqlConnector's API; or with `ObjectDisposedException`, which Npgsql throws when the PostgreSQL store
         reads the connection of a disposed transaction. Otherwise it reports it through the task, with the driver's
         exception, such as Npgsql's `InvalidOperationException` after a commit or a rollback, or on MySQL a
         `MySqlException` once a statement of the session, a statement that commits implicitly or a deadlock ended the
         transaction."
       - The four `<exception>` lines: "Thrown by the call: the connection of `transaction` is not one of the
         provider's database, or the transaction has ended and its object shows that, as the remarks of `IWorkStore`
         say."
       - MySQL's message reads as SQL Server's: "The transaction's connection is not one of MySqlConnector, or the
         transaction has ended: the MySQL store writes only on MySQL, in an open transaction." The comment of
         `WriteHeldAsync` says first, as `EnqueueAsync`'s does, that MySqlConnector sets the connection of a transaction
         that its API ended to null, so that the call refuses it, and then what MySqlConnector does not see.
       - `docs/storage.md`, PostgreSQL's "The handler's transaction": after "refuses the write once the transaction
         ended, with an `InvalidOperationException`," it adds "while the store's read of the connection of a disposed
         transaction throws `ObjectDisposedException` by the call". Its general section and MySQL's section say nothing
         otherwise, and stay.
     - *Shown unchanged.* Which exception, by the call or through the task, the commands sent, the rows and the outcome.
       The one difference outside the documentation is the words of MySQL's message, which the worker keeps as the
       reason of an attempt whose handler ended its transaction through MySqlConnector's API, against its rule; no test,
       outcome, metric or log line reads them, and the enqueue's message is not this entry's. The tests:
       `MySqlHandlerTransactionTests.A_handler_that_commits_and_begins_again_through_the_drivers_API_fails_the_outcomes_write`
       (`Retried`, or `Refused` with the lease reclaimed, the handler's row committed); SQL Server's two cases of a
       handler that commits and begins again; `HandlerTransactionConformance` case 5 on the three databases, with
       MySQL's two variants of its own. No case disposes the transaction on PostgreSQL, and none is added: that clause
       rests on Npgsql, as `WorkTransaction` does.
  2. **`HandOutWorkStore` records each fenced write once.**
     - *Place.* `src/Moltaro.Work.TestSupport/Doubles/HandOutWorkStore.cs`: `_reasons`, `Reasons`, `AddReason` and its
       two calls, `_completions`, `Completions` and its increment, and the head comment and the comment of `_lock`,
       which name them. Their readers: the five reads of `store.Reasons` in
       `src/Moltaro.Work.Tests/Workers/AttemptReasonTests.cs` and the one of `store.Completions` in
       `src/Moltaro.Work.Tests/Workers/FailedWaitTests.cs`; the architect counted three.
     - *What is wrong.* S1's `Writes` records each fenced write with its name and reason, so the two older recorders
       keep the same facts a second time, under the same lock and a counter of their own (`AGENTS.md`, "No redundant
       models").
     - *Simpler form.* Both recorders go. `AttemptReasonTests` reads `Assert.Single(store.Writes).Reason`, and
       `FailedWaitTests` `store.Writes.Count(write => write.Name == "complete")`, each with its expected value as it is.
       The recorders differ from `Writes` only for a write in a begun transaction that `TransactionWriteException`
       fails, which `Reasons` skipped; these cases begin none, and each makes one fenced write: its retry, its give-up
       or its completion.
     - *Shown unchanged.* The six cases pass with the same expected values.
- **To read.** [The refactoring sprint](process.md#the-refactoring-sprint); "A transaction that the session left" in
  S1's design; `docs/storage.md`, "A fenced write in a given transaction" and the handler's transaction of each
  database; the remarks and exceptions of `WorkTransaction.EnqueueAsync`.
- **Acceptance.** From `src`, `dotnet build`, `dotnet test` on the three databases and
  `dotnet format --verify-no-changes` pass after each commit. No entry touches a measured path or a statement: entry 1
  changes text that the call builds before any command, and entry 2 test code. Every statement count of the conformance
  suite passes unchanged.
- **Out of scope.** The question above; the messages of the enqueues and of PostgreSQL's fenced write; the architect's
  notes for S4.

### S4 · The release of 0.3.0

**Track:** light · **Branch:** `chore/release-0.3.0` · **Author:** Opus 5.5, `high` · **Needs:** S3R merged, and so
`v0.2.0` tagged.

- **Goal.** Everything needed to tag `v0.3.0`, as [branches and releases](branches.md#releases) says.
- **To read:**
  - The technical writer's first reading of the whole documentation, at `1768fff`, before S3's figures of the quiet
    run: no P1 or P2, seven P3 and nine P4. The coordinator took every P3, and P4s 1 to 8 with the small item under 9,
    as the writer suggested them; they are the acceptance below, each with its place and its fix, because the reading
    itself is not in the repository.
  - The architect's notes for S4, at the same commit: SQL Server's rate with the option on, README's Status, a word on
    upgrading from 0.2, the changelog's line on `WorkClaimResult`, and the length of the guide's Limitations; the
    acceptance below holds the first four, and the last is the technical writer's to judge.
- **Acceptance.**
  - The documents are compared with what exists, as `AGENTS.md`, "Documentation", says: `README.md`,
    `src/PackageReadme.md`, the guide, the concept, `docs/storage.md` and the explanations in both forms.
  - The measurement program runs again on the three databases, and README's figures are those of 0.3.0.
  - `<Version>` is `0.3.1-dev`.
  - `CHANGELOG.md` has the section of 0.3.0, one line per paragraph, each change with what an application meets, as in
    0.2.0's:
    - what is new: `HandleInTransaction`, `WorkItem.Transaction`, `WorkTransaction.DbTransaction` and `Connection`,
      `WorkClient.WakeAsync`, a busy worker's next due time and due reports from its claims, and the stop's hand-on of
      a known due time;
    - "Changes of the public contract that an application of 0.2 may meet" (the writer's P3 1):
      `IWorkStore.BeginTransactionAsync` is new, and `CompleteAsync`, `RetryAsync`, `GiveUpAsync` and `ReleaseAsync`
      take a `DbTransaction?` first, `null` for a transaction of the store's own, so a class that implements
      `IWorkStore`, such as a provider outside this repository, a decorator or a test double, no longer compiles until
      it has them; `WorkClaimResult` has two new positional parameters, `UntilDue` and `ReportDue`, so a positional
      construction or deconstruction no longer compiles, a decorator passes both on, and a store that returns `null`
      and `false` gives up a busy worker's hand-on; `WorkItem`'s constructor has a new optional last parameter, so
      source still compiles, but an assembly built against 0.2 is rebuilt;
    - that the schema stays at version 2: the upgrade is a package update, processes of both versions work side by
      side, and a rollback goes to 0.2;
    - the supported versions.
  - The technical writer's findings:
    - **Upgrading from 0.2** (P3 1). The guide gets "Upgrading from 0.2" beside "Upgrading from 0.1", in about three
      sentences: no schema change, so the upgrade is a package update; processes of 0.2 and 0.3 work side by side on
      version 2, because a claim of 0.3 only reads more, and a rollback to 0.2 needs nothing of the database; and a
      link to the changelog's section of 0.3.0. It says too that a queue turns `HandleInTransaction` on once every
      process of the queue runs 0.3, because a queue's options are declared alike in each process (R1).
    - **0.2 as the target of an upgrade from 0.1** (P3 2). "Upgrading from 0.1" opens with one sentence: 0.3 needs the
      same schema version 2, so what the section says of 0.2 holds for 0.3. `src/PackageReadme.md` says "the workers
      of 0.2 or later"; `docs/storage.md`'s "the next call of 0.2" and the guide's limitation "No downgrade" say "of
      0.2 or later".
    - **The package README** (P3 3). Its "Use" says after the handler, in one sentence, that under the queue's option
      `HandleInTransaction` the handler writes in a transaction that the worker begins for its attempt, and its writes
      commit only together with the outcome of its attempt, with a link to the guide's "The handler's transaction"; and,
      if a clause fits, that `WorkClient.WakeAsync` wakes a queue without an enqueue.
    - **README's rate of the handler's transaction** (P3 4). S3's figures are real, and their last bullet compares the
      rates, with a clause on SQL Server. What is left: that bullet defines the rate, 5,000 divided by the seconds the
      drain took, in the run that the paragraph above names; and once S4's run is in, it says in one sentence what that
      run shows where a rate with the option on is below the rate off (principle 13).
    - **The EF Core join** (P3 5). The guide's "The handler's transaction" adds one sentence after the join of a
      `DbContext` that the container creates: a context whose options enable a retrying strategy, as sample 09's do,
      cannot join, so the handler builds options of its own over the transaction's connection, as sample 14 does.
    - **`Groups` of `WorkClient.WakeAsync`** (P3 6). Its `<returns>` says "1 or more while a worker of the queue listens
      anywhere in the deployment, and 0 while none does, unless a member of the application's own is on the key or its
      ancestors", as the guide says. This is the one change of XML documentation in S4.
    - **README's Status** (P3 7). "Version 0.3.0", and the sentence that the handler's transaction and the wake are on
      `main` and come with the next version goes.
    - **README** (P4 1 to 3). The words of decision 7 stand once, in the bullet "At least once" of "What it is, and what
      it is not"; the Status bullet and the Limitations bullet keep only what they add. "To measure on another machine"
      moves before "The handler's transaction", or says "every figure above". The table's lead says "Counted on the
      client, per item; the round trips follow from the counts".
    - **The guide** (P4 4 and 5). "What else to know" of the handler's transaction gets a bullet with a link to "Before
      you start": the pool holds `Lanes` + 1 connections per worker of such a queue. Limitations gets two lines: the
      handler's transaction is always READ COMMITTED, with no choice of isolation; `WorkClient.WakeAsync` wakes one
      queue and does not say whether work waits.
    - **The explanations and storage** (P4 6 to 8, and the item under 9), each explanation in both forms. `waking`,
      steps 12 and 13: "(the transition `ReportDue`)", or another word in the text, since `WorkClaimResult.ReportDue`
      is a public member with another meaning. `docs/storage.md`, the claim's paragraph, names
      `WorkClaimResult.UntilDue` and `ReportDue`. `handler-transaction`, "A failure rolls them back and counts": "and
      counts, except after a stop", where a failure is a release. `architecture`, "One core, three databases": a
      handler that writes its own SQL changes that SQL with the database.
  - What this epic delivered is in the product documentation, and this document is removed.
  - The open questions: none is open on 6 December 2026; one that S4 opens goes to the owner at the close.
  - The technical writer reads the whole documentation a second time, beside the reviewer.
  - The coordinator tags `v0.3.0` once the pull request is merged and `main` is green, after `v0.2.0` (decision 9).
- **Out of scope.** Any change of behavior; XML documentation but that of `WorkClient.WakeAsync` above; the writer's P4
  9, a comparison in the concept's §8 of the handler's fenced outcome with River's `JobCompleteTx`, which has no fence:
  positioning, which the coordinator puts to the owner.
