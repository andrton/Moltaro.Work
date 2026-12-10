# Epic 4: Batches

**Status:** approved by the owner on 8 December 2026, with its contract, Q13 and X6 (decisions 3–5). Reconciled with
the first adopter's specification and checked against `main` at `71657d2` (`v0.4.0`). S1 is in progress.

## Goal

Version 0.5.0 of every package, with two features that the first adopter asks for:

- **A batch handler.** A worker hands up to `BatchSize` claimed items to one handler call and writes all their outcomes
  in one fenced command. Results stay per item: each item is completed, retried, deferred or given up on its own.
- **A batch enqueue.** One call enqueues many items in the caller's transaction, into any mix of queues and shapes, in
  one command.

## The First Adopter's Request

The first adopter moves three kinds of work onto the library: many small items, for which one claim share, one call
and one outcome command per item cost more than the work. Its measurements on 0.4, with 50 items, set the targets:

| Work | Statements today | Target | What the library gives |
| --- | ---: | --- | --- |
| Upkeep of many entities, one item each | 1.12 per item | ≤ 0.25 | 1 claim and 1 outcome command per 50 items: 0.04 |
| One change whose events reach several consumers | 7.26 per event | ≤ 3.00, of which ≤ 1 in the user's transaction besides the event's own insert | 1 command for all its items |
| 50 changes of the lines of one order | 51.12 per item | ≤ 2.00 | One call groups them by order; 1 claim and 1 outcome command |

It combines no batch with `HandleInTransaction`: work whose writes must commit with its outcome is handled one item per
transaction.

## Scope

**Included:** R1–R11, samples 16 and 17, the explanation `batches`, the release of 0.5.0.

**Left out:**
- a batch under `HandleInTransaction` (R4);
- an option that waits to fill a batch (decision 1b);
- a batch of dead reports, of takes or of requeues;
- any grouping by key in the library, and any order within a batch beyond the claim's;
- a new metric (R7);
- removing or changing the single-item API, and folding the single writes into the batch write;
- a change of the schema, which stays at version 2, or of the database requirements: no new right, connection option,
  compatibility level or server setting, but the one right of decision 6 on MySQL.

## Decisions of the owner

8 December 2026:

1. The coordinator's proposal, accepted:
   - **a.** The earlier draft is the base of this plan, the first adopter's specification its floor.
   - **b.** No option waits to fill a batch: batches fill only when items are due together, enqueued in one
     transaction, in a backlog, or through the enqueue's existing delay. The guide shows how a caller collects a batch
     with that delay (S1).
   - **c.** A throw fails the whole batch (R5), whose items share a backoff and may die together. D18 and the guide say
     so, and how a handler isolates a bad item with a result per item (S1).
   - **d.** A provider with no mechanism within today's database requirements (MySQL's ids per request in S3 is the
     known risk) stops its sprint before the implementation commit, and the coordinator brings the owner the question.
   - **e.** Standing permission as in Epic 3: push, pull request, and the squash of a closed sprint once every CI job
     passed. The night rule: decide by the recommendation when every guarantee is kept, record it and report it;
     anything that weakens a guarantee waits for the owner.
   - **f.** The owner's word for `v0.5.0` is given: the coordinator tags it once S4 is merged and `main` is green.
2. **The documentation is of high quality:** the explanation `batches`, animated in its main cases; the guide's
   sections on batches; D18; `docs/storage.md`'s lock order and bounds; `README.md`, short, with the numbers;
   `src/PackageReadme.md`. A technical writer reads beside the reviewer on every sprint with documentation a reader
   meets, samples included, and the whole documentation twice before the release.
3. **This plan and its contract are approved.**
4. **Q13: (a).**
5. **X6 is approved.**
6. **MySQL's batch enqueue, decision 1d after S3's study: the temporary table on the caller's connection** (the study's
   candidate A). MySQL's `EnqueueManyAsync` passes its requests through a temporary table on the caller's connection,
   as the store's own `moltaro_work_step` passes ids, so that one command gives every request its exact result: the id,
   `Added`, `Coalesced`, `KeyActive`, and `Added` for a revived dead coalescing item. A new item gets its id by a
   statement of its own, followed by capturing `LAST_INSERT_ID()` into that table, so no consecutive allocation of ids
   is assumed. So `CREATE TEMPORARY TABLES` becomes a requirement of the database user through which an application
   enqueues a batch on MySQL; the store's own user already needs it.

## Requirements

| # | Requirement | Level | Today |
| --- | --- | --- | --- |
| R1 | `WorkEnqueueRequest`, and `WorkTransaction.EnqueueAsync` of a list of them. Every request is checked as a single enqueue checks it, before anything is written; an invalid one writes nothing and is named by its index. One `WorkEnqueueResult` per request, in request order; an empty list sends nothing; at most 1,000 requests. `WakeAsync` after the commit wakes each queue the call reached once; a rollback leaves nothing | Must | No: one command per item |
| R2 | The effects and results are those of the requests' single enqueues in request order: a second request of a coalescing key changes the item of the first as a second single enqueue would; a log or run key whose item an earlier request added gives `KeyActive`; the item keeps the scope of the request that added it; a dead coalescing item is revived as a single enqueue revives it. The rows that may be locked are written in (queue, key) order, the requests of one key in request order, so the ids of new items, and their claim order, need not follow the request order. **Key order** is the order of the provider's key index under its binary collation, computed in SQL, never in .NET | Must | No |
| R3 | `IWorkStore.EnqueueManyAsync` on the three providers, one command per call carrying every value a single enqueue accepts, the revive and SQL Server's handling of a duplicate key inside it. Two batch enqueues of shared keys in opposite orders both commit, and so do a batch enqueue and a batch outcome over the same keys. No driver's parameter limit applies below 1,000 requests; on MySQL the payloads together are bounded by `max_allowed_packet` | Must | No |
| R4 | `IWorkBatchHandler` and `WorkWorkerOptions.BatchSize`, 1 to 1,000, default 1. A worker on a batch handler claims up to free lanes × `BatchSize` items, splits them in claim order into batches of at most `BatchSize`, and runs each batch as one call on one lane, so `Lanes` still counts concurrent calls. The wait, the claim after a full claim, the due-time hand-on and the turns of reports keep their rules with that count; nothing waits to fill a batch. Refused at construction: a queue with `HandleInTransaction` on, `Lanes × BatchSize` above 1,000, and a `BatchSize` above 1 for a worker on `IWorkHandler` | Must | No |
| R5 | One result per item, in the items' order, each kind on its own: `Completed`, `Retry`, `GiveUp` with its dead report, `Defer` without spending an attempt; a coalescing item enqueued again while held runs again. A list of another length, a `null` list or element, or a throw fails every item as a single failure does: a counted retry with the backoff of its attempt, or a give-up at the limit. An item claimed beyond its attempt limit is given up in the outcome command without the handler; a batch with no other item calls no handler | Must | No |
| R6 | `IWorkStore.WriteOutcomesAsync`: one command, in a transaction of the store's own, for the claims of one batch, any mix of kinds, carrying every reason a single write accepts, each fenced on its own: a claim whose fence no longer holds is refused and the others are written; one flag per outcome. It locks as the single writes do, in an order its SQL takes, never its input's: items with a key in key order through each provider's protocol (the key's row on MySQL, the key's entry in the unique index on SQL Server, the item's row on PostgreSQL), then items without a key in id order; after every item, the scope rows and the reports of the written items, in an order that no other statement of the library inverts | Must | No: one command per item |
| R7 | Each claim keeps its own lease, renewed by the existing heartbeat, which covers at most `Lanes × BatchSize` ≤ 1,000 claims. The call's token is cancelled at the earliest refused or ended lease of its claims, at the attempt timeout, which bounds the whole call, and at the stop. The worker is **releasing** at the stop, even after the timeout, and when the heartbeat refused a claim of the batch before the timeout; it then writes each claim as at a stop today (Q13): `Completed` completes, `Defer` defers, any other claim still held is released with its attempt given back, except, after a refusal, one whose own lease had ended. Otherwise, after an ended lease or the timeout, R5 applies, counted. This is today's rule for a single attempt; a batch adds only the release of a refused claim's batch-mates. An over-limit item is given up even while releasing, as a single worker gives it up at once. A killed worker leaves the batch to its leases, each attempt counted, and an old holder's write changes nothing. Dead reports stay one per lane; `AttemptEnded`, counters, gauges and log lines stay per item, and a failed outcome command raises `Failed` once; the stop hands the signal on once per batch it released | Must | Partly: the rules exist per item |
| R8 | R1–R7 on PostgreSQL, SQL Server and MySQL, held by the conformance suite, with the commands counted: a batch enqueue of N requests is 1 command for N = 1, 10 and 1,000; a batch of N items costs 1 claim, 1 outcome and at most 1 heartbeat command per interval, for N = 1, 10 and 50 and any mix of results | Must | No |
| R9 | `AddWorkBatchWorker<THandler>` registers a batch worker as a worker is registered, the handler resolved in a scope of its own per batch and per dead report | Must | No |
| R10 | The single-item API and its behavior are unchanged, and no existing test changes an assertion. The two new members of `IWorkStore` are required, not default methods that loop the single writes and hide the counts: a breaking change for a third-party store only. The schema stays at version 2, a rollback to 0.4 needs nothing in the database, and no database requirement is new (decision 1d) but one: on MySQL, the user through which an application enqueues a batch needs `CREATE TEMPORARY TABLES` (decision 6) | Must | – |
| R11 | The measurement program reports commands per item and items per second at `BatchSize` 1, 10 and 50 per provider, and README shows them. Samples 16 and 17; the documentation of decision 2; `CHANGELOG.md` 0.5.0 with "Upgrading from 0.4"; 0.5.0 of every package on nuget.org | Release | No |

## Acceptance

| # | Behavior | Proven by |
| --- | --- | --- |
| AC1 | R8's counts for a batch; at 50 items, claim and outcome cost at most 0.05 commands per item | `BatchOutcomesConformance`, `BatchWorkerConformance` |
| AC2 | R8's count for a batch enqueue, a revive among the requests | `BatchEnqueueConformance` |
| AC3 | Each result kind alone and mixed in one batch gives the rows of the single write | `BatchOutcomesConformance` |
| AC4 | A refused fence among written outcomes; an old holder's outcome after a takeover changes nothing | `BatchOutcomesConformance` |
| AC5 | R5's failures fail the whole batch, counted; an over-limit item is given up without a call; R7's precedence, a hung handler among them | `AttemptPolicyTests`, `BatchWorkerTests` |
| AC6 | A refused claim cancels the call and releases the batch's other claims, their attempts given back, while a `Completed` returned after it completes (Q13); a stop does the same and hands the signal on once; an ended lease counts the attempt | `BatchWorkerTests`; `BatchWorkerConformance` on PostgreSQL |
| AC7 | R4's three refusals; R7's reports one per lane, and `AttemptEnded`, counters and gauges per item | `BatchWorkerTests` |
| AC8 | R1–R3 | `BatchEnqueueTests`, `BatchEnqueueConformance` |
| AC9 | R11's measurement, shown in README | The measurement program |
| AC10 | Samples 16 and 17; the guide's sections of decision 2; D18 | Read by the technical writer |
| AC11 | `CHANGELOG.md` 0.5.0; every package on nuget.org; `v0.5.0` tagged (decision 1f) | The release |
| R6 | A batch claimed out of key order and a caller enqueuing its keys in key order, run at once, both commit, the outcome observed blocked; so do two batches over one reclaimed pair | `BatchOutcomesConformance` |
| R9 | R9, and a second worker of its queue refused | `AddWorkBatchWorkerTests` |
| R10 | R10's guarantees | The suite; the guide's upgrade |

## Contract

For the owner's approval; S1 and S3 write it as it stands, with XML documentation of what each member guarantees.

**Core, `Moltaro.Work`, S1:**

```csharp
public interface IWorkBatchHandler
{
    // One result per item, in the items' order; anything else, or a throw, fails the whole batch (R5). The token is
    // cancelled as R7 says.
    Task<IReadOnlyList<WorkHandlerResult>> HandleAsync(
        IReadOnlyList<WorkItem> items, CancellationToken cancellationToken);

    // As IWorkHandler.HandleDeadAsync: one dead item at a time, at least once.
    Task HandleDeadAsync(WorkItem item, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class WorkWorkerOptions
{
    // The most items one call of a batch handler gets; 1 to 1000, checked by the worker's constructor.
    public int BatchSize { get; set; } = 1;
}

public sealed class WorkWorker
{
    // ArgumentNullException: client, queue or handler. ArgumentOutOfRangeException, ParamName the option's name: an
    // option outside its range, BatchSize among them. ArgumentException, ParamName "HeartbeatInterval": as today;
    // ParamName "BatchSize": Lanes × BatchSize above 1,000; ParamName "queue": the queue's HandleInTransaction is on.
    public WorkWorker(WorkClient client, WorkQueue queue, IWorkBatchHandler handler, WorkWorkerOptions? options = null);

    // The constructor over IWorkHandler gains one refusal: ArgumentException, ParamName "BatchSize", above 1.
}

// What a batch outcome writes for a claim; a defer is a release with the handler's delay.
public enum WorkOutcomeKindEnum { Complete = 1, Retry = 2, GiveUp = 3, Release = 4 }

// Delay for Retry and Release, Reason for Retry and GiveUp, as the single writes take them.
public sealed record WorkOutcome(
    WorkClaim Claim, WorkOutcomeKindEnum Kind, TimeSpan Delay = default, string? Reason = null);
```

**Provider contract, `IWorkStore`,** two required members:

```csharp
// S1. Writes the outcomes of one batch in one command, in a transaction of the store's own, each fenced on its own;
// true where written. The core passes 1 to 1,000 outcomes of claims of one queue, each claim once. A DbException
// leaves every item as it was. Locks as R6 says.
Task<IReadOnlyList<bool>> WriteOutcomesAsync(
    IReadOnlyList<WorkOutcome> outcomes, CancellationToken cancellationToken);

// S3. Writes the requests in one command of the caller's transaction, with the effects of R2, and returns one result
// per request, in request order. The core passes 1 to 1,000 checked requests. Throws ArgumentException when the
// transaction's connection is not of the provider's database, writing nothing; a DbException as a single enqueue's.
Task<IReadOnlyList<WorkEnqueueResult>> EnqueueManyAsync(
    DbTransaction transaction, IReadOnlyList<WorkEnqueueRequest> requests, CancellationToken cancellationToken);
```

**Core, `Moltaro.Work`, S3:**

```csharp
public sealed record WorkEnqueueRequest(
    WorkQueue Queue, string? Key = null, string? Scope = null, string? Payload = null, TimeSpan? Delay = null);

public sealed class WorkTransaction
{
    // Thrown by the call, writing nothing and leaving the transaction open: ArgumentNullException (requests) for the
    // list; ArgumentOutOfRangeException (requests) above 1,000; for request i, the exception a single enqueue throws
    // for that check, ArgumentNullException for a null request or queue, with ParamName "requests" and a message
    // naming i; InvalidOperationException and ObjectDisposedException as a single enqueue; after every request's
    // checks, the provider's ArgumentException (transaction) for a transaction of another database. Reported by the
    // task: DbException and OperationCanceledException, after which the transaction refuses further enqueues.
    public Task<IReadOnlyList<WorkEnqueueResult>> EnqueueAsync(
        IReadOnlyList<WorkEnqueueRequest> requests, CancellationToken cancellationToken = default);
}
```

**Hosting, `Moltaro.Work.Hosting`, S1:**

```csharp
// ArgumentNullException: services or queue. ArgumentException (queue): the container already has a worker of a queue of
// that name, of either kind. A refusal of the worker's constructor fails the host's start.
public static IServiceCollection AddWorkBatchWorker<THandler>(
    this IServiceCollection services, WorkQueue queue, Action<WorkWorkerOptions>? configure = null)
    where THandler : class, IWorkBatchHandler;
```

**Changed documentation, S1:** `Lanes`, `AttemptTimeout`, `RunAsync`, the bounds of `ClaimAsync` and `HeartbeatAsync`
(1,000, `Lanes × BatchSize`), `WorkItem.Attempt` and `WorkAttemptOutcomeEnum.Released` (a release after a batch-mate's
refusal), and `AddWorkWorker` (a worker of either kind).

**Concept.** A new decision, of which S1 writes the first three sentences and S3 the last:

| # | Decision | Why |
| --- | --- | --- |
| D18 | A worker may hand up to `BatchSize` claimed items, a batch, to one call of a batch handler; it never waits to fill a batch, and never runs one under `HandleInTransaction`. Each item keeps its own lease, fence and result, and the outcomes of a batch are written in one command, each fenced on its own. A throw, or a result list that does not fit the items, fails every item of the batch, each with the backoff of its attempt: items that fail together share a backoff where their attempts match and may die together, as they may when their worker dies, so a handler isolates a bad item by returning a result for each. A batch enqueue writes many requests, of any queues and shapes, in one command, with the effects of the single enqueues in request order, though not their ids or claim order | One claim share, one call and one outcome command per item cost more than the work of many small items. The library cannot tell which item a throw belongs to, so it fails them all, and the attempt limit ends a batch that keeps failing |

Section 7's non-goal "delivery of one item to many consumers" stays: a batch enqueue writes one item per request.

## The Samples, As An Application Writes Them

`16-BatchHandler`:

```csharp
// A log item per change of an order line, {"order":17,"line":3,"quantity":2}: a coalescing key per order would lose
// the changes, since a coalescing item carries no payload. A batch applies each order's changes and totals it once.
internal sealed class OrderLinesHandler(Orders orders) : IWorkBatchHandler
{
    public async Task<IReadOnlyList<WorkHandlerResult>> HandleAsync(
        IReadOnlyList<WorkItem> items, CancellationToken cancellationToken)
    {
        LineChange[] changes = items.Select(item => LineChange.Parse(item.Payload!)).ToArray();
        var results = new WorkHandlerResult[items.Count];
        foreach (var order in Enumerable.Range(0, items.Count).GroupBy(i => changes[i].Order))
        {
            // An order that fails retries its own lines alone; a throw would fail the whole batch.
            bool applied = await orders.TryApplyAsync(order.Key, order.Select(i => changes[i]), cancellationToken);
            foreach (int i in order)
            {
                results[i] = applied ? WorkHandlerResult.Completed : WorkHandlerResult.Retry("Its order is locked.");
            }
        }

        return results;
    }
}

// In the host: at most 50 items in one call.
builder.Services.AddWorkBatchWorker<OrderLinesHandler>(Queues.OrderLineChanges, options => options.BatchSize = 50);
```

`17-BatchEnqueue`:

```csharp
// One change of order 17, in the application's transaction: the coalescing item of its summary and the log items of
// two notices, two queues of different shapes, in one command. Each queue is woken once after the commit.
await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
// ... the application's own write of order 17, in that transaction ...
WorkTransaction work = client.Join(transaction);
IReadOnlyList<WorkEnqueueResult> results = await work.EnqueueAsync(
    [
        new WorkEnqueueRequest(Queues.OrderSummaries, Key: "order-17"),
        new WorkEnqueueRequest(Queues.OrderNotices, Payload: """{"order":17,"to":"customer"}"""),
        new WorkEnqueueRequest(Queues.OrderNotices, Payload: """{"order":17,"to":"warehouse"}"""),
    ],
    cancellationToken);
await transaction.CommitAsync(cancellationToken);
await work.WakeAsync(cancellationToken);
foreach (WorkEnqueueResult result in results)
{
    Console.WriteLine($"{result.Status}, item {result.ItemId}");
}
```

## Open Questions

The earlier draft's two questions, the standing permission and the tag, are answered by decisions 1e and 1f. Both
questions of this plan are answered, and the [register](open-questions.md) records them.

| # | Question | Answer |
| --- | --- | --- |
| Q13 | What a releasing batch (R7: the stop, or a claim the heartbeat refused before the timeout) writes for its results | The owner, 8 December 2026: (a), as at a stop today, per item: `Completed` completes, `Defer` defers, anything else releases each claim still held, its attempt given back. R7 and the contract are written to it |
| Q14 | Whether the store retries a batch outcome that ended as a deadlock victim, as the two studied systems retry their set writes (S1's study) | The coordinator, 8 December 2026, by `docs/storage.md`'s rule for a single fenced write: no retry; the batch is left to its leases. R6's lock order keeps the library's own writes from deadlocking each other; the guide's caveat names the caller's case. The owner may overturn it |

## Sprints

### Rules for every sprint

- **The process.** The [development process](process.md): on the full track three commits, a reviewer and a breaker,
  at `xhigh`; a technical writer at `xhigh` on every sprint with documentation a reader meets, samples included
  (decision 2), reading what its brief names.
- **Branches.** `epic-4/sprint-01-batch-handler`, whose first commit lands this plan, as Epic 3's did, and enters X6 under
  "Approved, not in force yet" in `docs/work/exceptions.md`;
  `epic-4/sprint-02-batch-outcome-providers`; `epic-4/sprint-03-batch-enqueue`; `epic-4/sprint-03r-architects-list` if
  entries are taken; `chore/release-0.5.0` for S4. Each is cut from `main` after the previous merge.
- **Models and effort.** Every agent is Opus 5.5, at the effort of [Models and effort](process.md#models-and-effort);
  each brief names its implementer's.
- **To read, for every sprint,** as on `main` when it starts: `AGENTS.md`, the concept, the development process,
  [branches and releases](branches.md), `docs/storage.md`, `docs/guide.md`, and this plan with the owner's decisions.
- **Tests,** as in Epic 3: a behavior not implemented yet skipped with `SkipReason`; a provider's test project fails,
  never skips, without its database; the database's clock moved with `ConformanceDatabase.MoveClockAsync`; commands
  counted with `StatementCount`.
- **Samples.** Each runs to the end with `dotnet run`, on PostgreSQL through `MOLTARO_WORK_POSTGRESQL`; in the contract
  commit it reports `Stops here: <what> is not implemented yet.`.
- **Every implementer of `IWorkStore`** gets a new member in the commit that adds it: the three stores,
  `HandOutWorkStore` (`Moltaro.Work.TestSupport/Doubles`), `RecordingWorkStore` (`Moltaro.Work.Tests/Doubles`) and
  `CountingWorkStore` (`Moltaro.Work.Measurements/Counting`), as edits that state nothing new.

### Order And Status

Stage 1 is S1–S3 and its review; stage 2 is the release. The thinnest path runs first: the batch handler on
PostgreSQL, then the other providers, then the batch enqueue.

| Sprint | Result | Track | Status |
| --- | --- | --- | --- |
| S1 | Batch handler on PostgreSQL | Full | Done: three review rounds, and the breaker's probes all passed. The contract states the lock order that holds: the scope rows and reports of the written items after every item, in an order no other statement inverts. Sample 16 gives up an item whose payload is not a line change instead of failing its batch |
| S2 | Batch outcome on SQL Server and MySQL | Full | Done: three review rounds, and the breaker's probes all passed. A refusal without a lock, added for a test helper, hid the lock order of keyless items from the two-batch cases; it was removed, SQL Server's wait for blocked sessions follows a chain of waiters, and both two-batch cases now assert that the old holder's outcome waits. SQL Server's BIN2 orders keys by UTF-16 code units, PostgreSQL's and MySQL's collations by code point |
| S3 | Batch enqueue | Full | Done: three review rounds. The collation twins now include keys whose binary and linguistic orders differ, which PostgreSQL's default collation needs. The breaker found SQL Server's enqueue loop going round past the caller's `LOCK_TIMEOUT`, a defect of the single enqueue since 0.2; each pass is now one TRY. On MySQL the batch enqueue works with `sql_safe_updates` on, and `NO_BACKSLASH_ESCAPES` is a stated requirement. The documents of the epic were rewritten for a reader at the owner's word |
| S3R | The architect's list, if an entry is taken | Refactoring | Done: one round of review. One body for the two worker registrations, one status mapping of an enqueue per provider, and seven public documentations of a dead item's report that name both handlers. The entry of the conformance cases that allowed real time went to a test fix of its own |
| S4 | Measurement, documents and the release of 0.5.0 | Light | Waiting for stage 1 |

### S1 · Batch Handler On PostgreSQL

**Track:** full · **Branch:** `epic-4/sprint-01-batch-handler` · **Implementer:** Opus 5.5, `xhigh` · **Needs:** the
owner's approval of this plan, and the study below.

- **Goal.** R4–R7 and R9, and R8 on PostgreSQL.
- **The study, its first step** (`high`). No study covered a batch handler or a set write of outcomes, so S1 begins with
  a bounded one ([process](process.md#a-study-comes-before-a-design)) that changes no file; the planner and the
  coordinator read its report before the contract commit.
  - Sources, at pinned commits, licences checked on 8 December 2026: graphile-worker (MIT), its batch jobs and its
    completion and failure of many jobs in one statement; River (MPL-2.0: ideas only, listed in the pull request), its
    completer's set-state of many jobs.
  - Questions: what a throw, one element's failure and a lost job mean for the other items; what guards each outcome
    of a set write, and in which order it locks rows; the costs and bounds each documents. A finding that changes the
    contract goes to the owner.
  - Done on 8 December 2026, at graphile-worker `097ea49` and River `1f19003`; nothing adapted. Taken: a result per
    element, a throw failing the whole batch (graphile-worker); parallel arrays for the set write (an idea of River's,
    listed in the pull request). Both guard less than R6 and lock in their input's order, so the fence per claim and
    the ordered lock are designs of our own. Each outcome's flag comes from the write's `RETURNING`, keyed by
    position as `HeartbeatSql` does, never from a re-read. Q14 answers the study's one question.
- **Contract.** The S1 parts above. Inside, `AttemptPolicy` decides each claim's write from facts, none of them a type
  of the library: how the handler ended, the stop, a refusal before the timeout, and the claim's own ended lease;
  `GetWrite`'s `stopping` becomes `releasing`.
- **Edits that state nothing new,** in the contract commit: `SqlServerWorkStore` and `MySqlWorkStore` throw
  `NotSupportedException` from `WriteOutcomesAsync` until S2; `HandOutWorkStore` refuses it until the tests commit
  gives it the double's behavior: each outcome recorded as its single write, `RefusesWrites` honored, a give-up's
  report; `RecordingWorkStore` throws `NotExpected`; `CountingWorkStore` passes it on and counts one transaction of the
  store's own; the tests that name `stopping` name `releasing`; the `null!` handler of `WorkWorkerTests.cs:41`, which
  the new overload makes ambiguous, is cast to `IWorkHandler`.
- **To read,** besides the rules: the study's report; `WorkWorker`, `WorkAttempt`, `WorkLanes`, `AttemptPolicy`,
  `LeasePolicy`, `WaitState`; the guide's Workers and Handlers; `docs/storage.md`'s "Lock order"; PostgreSQL's
  `WriteHeldAsync`, `EndingHold` and fenced SQL; the explanation `waking`.
- **Design notes.**
  - A take of reports still asks for the free lanes, one report per lane; a claim's last batch is the shorter.
  - One `WriteOutcomesAsync` per batch, over-limit items included; a failed command leaves the batch to its leases. A
    release after a refusal is followed by the freed lane's claim or look; only the stop hands the signal on.
  - PostgreSQL locks the items with one `SELECT … ORDER BY` key order and id `FOR UPDATE`, whose locks follow its
    sort, before the set writes; a set `UPDATE … FROM unnest` would lock in its join order. Its arrays carry every
    value a single parameter carries.
- **Acceptance.**
  - `Moltaro.Work.Tests/Policy/AttemptPolicyTests` (AC5); `Moltaro.Work.Tests/Workers/BatchWorkerTests` (AC5–AC7).
  - `BatchOutcomesConformance` (AC1, AC3, AC4, the R6 row) and `BatchWorkerConformance` (AC1, AC6) in
    `Moltaro.Work.TestSupport/Conformance`, derived by `Moltaro.Work.PostgreSql.Tests` alone until S2, so that no case
    is skipped by provider (Epic 1's X3).
  - `Moltaro.Work.Hosting.Tests/Registration/AddWorkBatchWorkerTests` (R9).
  - Sample `16-BatchHandler` as sketched, and its row in README's Samples.
  - The guide: `BatchSize` in the Workers table, and a section on batch handlers: when to use one, and when not, a
    coalescing key per group serving a handler that needs no item's data; how a handler groups items, and that on a
    scoped queue a claim takes one item per scope; how batches fill (decision 1b), with a caller's delay to a shared
    instant, such as the next whole ten seconds, since a fixed delay only moves each item; why a throw fails the whole
    batch, that a dying worker counts every item's attempt, and how a handler isolates a bad item (decision 1c); the
    exclusion of `HandleInTransaction`; R7 as a user meets it, including that a claim whose own lease ended cancels the call, so its batch-mates spend an
    attempt if the handler throws; the deadlock caveat: a caller's transaction that
    enqueues several keys of a held batch out of key order can deadlock with the batch's outcome, which then fails and
    leaves the batch to its leases; the new limitations.
  - The concept: D18's first three sentences; sections 4 and 9; "in a batch" of a claim in sections 2, 3 (rule 4) and
    4 becomes "in one claim", so that a batch is the items of one call. `docs/storage.md`: the batch outcome, its lock
    order, the bounds and the release. Every sentence that sizes a claim by the free lanes, in README, the guide,
    `docs/storage.md` and the explanation `waking`; `architecture` gains the batch handler and its operation; both
    forms.
  - The explanation `docs/explanations/batches.md` and `.html`, created, its HTML animated as `claim-lease-fence.html`
    is, each step with a caption and the test that holds it, in two main cases:
    1. One batch from claim to outcome: a claim of free lanes × `BatchSize`, the split into lanes, one call, a result
       per item, and one fenced outcome command with a refused claim among the written ones.
    2. A refused claim in the middle of a batch: the call cancelled, the other claims released with their attempts
       given back.

    `README.md`'s Documentation list and `docs/README.md` gain it.
- **Breaker's targets, in order:**
  1. The fence per claim: a reclaimed claim among written ones, an old holder's batch after a takeover, the outcome
     racing the heartbeat.
  2. The lock order, against single writes, enqueues of the batch's keys in both orders, claims, the heartbeat, takes
     and deletes, on many lanes: no deadlock but the guide's caveat.
  3. Equality with the single writes, row by row, reports and scope rows included.
  4. R4, and R7's precedence with a handler that ignores its token.
  5. AC1's counts, and a worker of `BatchSize` 1 sending what it sent in 0.4.
  6. A claim of free lanes × `BatchSize` on a scoped queue still takes one item per scope (the study: graphile-worker
     broke its matching rule when it began fetching many jobs at once).
- **The technical writer reads** sample 16, the guide's new and changed parts, the XML documentation, D18, the parts of
  `docs/storage.md`, and the explanations `batches`, `waking` and `architecture` in both forms.
- **Out of scope.** The batch enqueue; SQL Server and MySQL; README's Status, which waits for S2.

### S2 · Batch Outcome On SQL Server And MySQL

**Track:** full · **Branch:** `epic-4/sprint-02-batch-outcome-providers` · **Implementer:** Opus 5.5, `xhigh` ·
**Needs:** S1 merged.

- **Goal.** `WriteOutcomesAsync` on SQL Server and MySQL: R6–R8 on every provider.
- **Contract.** None new. The tests commit adds S2's cases to S1's conformance classes; the implementation commit
  derives the classes in `Moltaro.Work.SqlServer.Tests` and `Moltaro.Work.MySql.Tests`.
- **To read,** besides the rules: S1's PostgreSQL command; SQL Server's `EndingHold` and `LockKeyEntry`; MySQL's
  `WriteHeldAsync` with its comment and `LockHeldThroughKeySql`; each provider's `Store/LockOrderTests`;
  `docs/storage.md`, the requirements and rights of each database.
- **Acceptance.** S1's conformance classes pass on both (AC1, AC3, AC4, the R6 row), with 1 outcome command for N = 1,
  10 and 50; 1,000 outcomes with reasons of 4,000 characters, and reasons holding U+0001, U+FFFF and CR LF, each the
  single write's row; README's Status names the batch handler; `docs/storage.md` says how each provider passes its
  list and locks.
- **Design notes.** Within today's requirements; `UPDLOCK` and InnoDB's locking reads lock rows as the access path
  reaches them, before any `ORDER BY`.
  - SQL Server: the list in one XML parameter read with `nodes()`, at every compatibility level the library supports
    (`OPENJSON` needs 130, a table-valued parameter a type in the schema): numbers as attributes, each text as base64
    of its UTF-16, read as `xs:base64Binary` into `varbinary(max)` and cast to `nvarchar`, since XML 1.0 cannot
    carry most control characters or U+FFFF and folds CR LF. The rows are put in key order in a table variable, then
    locked by one `UPDLOCK` seek per position; keys compare under `COLLATE Latin1_General_100_BIN2`. Today's two
    parameters per position do not fit under 2,100 at 1,000 outcomes.
  - MySQL: the store's own transaction already passes ids through the session's temporary table under the existing
    right `CREATE TEMPORARY TABLES`. A list read with `JSON_TABLE`, each column `ERROR ON ERROR` so that nothing is cut
    or nulled silently, compares keys under `utf8mb4_0900_bin`. The key rows are locked in key order by a read that
    follows it, for example the temporary table filled in key order and joined first with `STRAIGHT_JOIN`; S2 proves
    its mechanism before the implementation commit, or decision 1d applies.
- **Breaker's targets, in order:** the fence per claim, as in S1; the lock order against single writes, enqueues and
  the heartbeat, with callers at REPEATABLE READ on MySQL and the keys U+E000 and U+10000; equality with the single
  writes, with reasons holding the characters XML cannot carry; 1,000 outcomes with keys differing only in case or
  outside the Basic Multilingual Plane; AC1's counts.
- **The technical writer reads** README's Status and the parts of `docs/storage.md`.
- **Out of scope.** The batch enqueue.

### S3 · Batch Enqueue

**Track:** full · **Branch:** `epic-4/sprint-03-batch-enqueue` · **Implementer:** Opus 5.5, `xhigh` · **Needs:** S2
merged, and the study below.

- **Goal.** R1–R3, and R8 for the enqueue, on all three providers.
- **The study, its first step** (`high`), bounded as S1's: no study covered a set insert with a result per request.
  - Sources: graphile-worker's `add_jobs` (MIT); Oban's `insert_all` and its MySQL engine Dolphin (Apache-2.0); River's
    `JobInsertFastMany` (MPL-2.0, ideas only); the MySQL manual on `innodb_autoinc_lock_mode`.
  - Questions: duplicates of one key in a call; the lock order of a set insert and its deadlocks; bounds and costs.
    On MySQL, how up to 1,000 ids reach the one result set that comes last: `LAST_INSERT_ID()` holds one value (X4),
    user variables need `AllowUserVariables`, a temporary table needs a right on the caller's connection, a result set
    per request breaks `EnqueueKeyedSql`'s rule, and a final `SELECT` finds no item without a key; and whether a
    multi-row `INSERT … VALUES` gets consecutive ids under the default mode 2, as `INSERT … SELECT` does not.
- **Contract.** The S3 parts above, which the three stores refuse with `NotSupportedException` in the contract commit.
  That commit names MySQL's mechanism: the temporary table on the caller's connection of decision 6, recorded in
  `docs/storage.md`'s requirements and rights of MySQL and in the guide's MySQL checklist as a requirement that the
  batch enqueue brings and the single enqueue does not. It also moves X6 below to "In force" in
  `docs/work/exceptions.md`.
- **X6, proposed for the owner's approval with this plan.** Rule: principle 10, a limit an application can observe is
  an option. Departure: `WorkTransaction.EnqueueAsync` refuses more than 1,000 requests, a constant that no column
  fixes. Why: one command's size, and the locks one statement takes in the caller's transaction, a bound the claim shares.
  Kept small by: a caller splits a longer list. Approved: by the owner with this plan. Since: S3. Until: permanent.
  `BatchSize` and `Lanes × BatchSize` need no entry: they are options, checked when the worker is created.
- **Edits that state nothing new,** in the contract commit: `HandOutWorkStore` and `RecordingWorkStore` refuse the
  member until the tests commit gives `RecordingWorkStore` a double's behavior, recording the requests and answering
  each; `CountingWorkStore` passes it on and counts nothing, as for a single enqueue.
- **To read,** besides the rules: the study's report; the concept, D1, D2 and D9; `docs/storage.md`, the enqueue and its
  lock order on each provider; `WorkTransaction.EnqueueAsync` and `WakeAsync`; each provider's enqueue SQL, MySQL's
  `EnqueueKeyedSql` with its comment.
- **Design notes.** PostgreSQL: arrays with `unnest`; duplicates of one key applied in request order inside the
  command, since `ON CONFLICT DO UPDATE` refuses a row twice (21000); the revive in the command. SQL Server: S2's list,
  text in base64, and the single enqueue's duplicate-key handling inside the command. MySQL: the study's answer.
- **Acceptance.**
  - `Moltaro.Work.Tests/Enqueue/BatchEnqueueTests`, over `RecordingWorkStore`, and `BatchEnqueueConformance` on the
    three providers: R1–R3, AC2 and AC8, with keys, scopes and payloads holding U+0001, U+FFFF and CR LF and a payload
    of spaces only, each the single enqueue's row.
  - Sample `17-BatchEnqueue` as sketched, its row in README's Samples, and README's Status.
  - The guide's enqueue section: the batch enqueue, its limits, results and errors (after a failed command the caller
    rolls back; the database may have undone the failed statement alone, so part of the call stands until then); that
    ids and claim order need not follow the request order; the new limitations.
  - D18's last sentence, and the concept's sections 4 (`EnqueueManyAsync`) and 9 (`BatchEnqueueConformance`); `docs/storage.md`, the batch enqueue and its lock order; `architecture` gains
    `EnqueueManyAsync`; the explanation's third main case, animated as the first two: a batch enqueue in the caller's
    transaction, its effects in request order, and one wake per queue after the commit.
- **Breaker's targets, in order:**
  1. Atomicity: an invalid request or a rollback leaves nothing; a failed command closes the transaction.
  2. Equality with the single enqueues in request order: each shape, every duplicate, the characters XML cannot carry.
  3. Concurrency: opposite orders, batch outcomes, single enqueues and claims, the keys U+E000 and U+10000.
  4. Ids per request under concurrent inserts.
  5. Counts and limits, at 1,000 requests with the longest keys and payloads.
- **The technical writer reads** sample 17, the guide's enqueue section, the XML documentation, D18, the parts of
  `docs/storage.md`, README's Status, and the explanations `batches` and `architecture` in both forms.
- **Out of scope.** The worker.

### The Architect's Review And S3R

After S3 is merged, the architect reviews stage 1 as the process says. S3R exists only if entries are taken: branch
`epic-4/sprint-03r-architects-list`, refactoring track, refactorer at `high`, `xhigh` for an entry in claiming, fencing
or a provider's SQL, no breaker and no technical writer.

### S4 · Measurement, Documents And The Release Of 0.5.0

**Track:** light · **Branch:** `chore/release-0.5.0` · **Author:** Opus 5.5, `high`, with a reviewer and a technical
writer · **Needs:** S3, and S3R if there is one, merged; the technical writer's first reading of the whole
documentation, made before this brief is completed, whose findings become its acceptance.

- **Goal.** Everything needed to tag `v0.5.0`, as [branches and releases](branches.md#releases) says: R11.
- **Acceptance.**
  - The measurement program adds a batch handler beside `CompletingHandler` for AC9; README's Performance shows its
    numbers, from one run on a quiet machine.
  - The documents compared with what exists, as `AGENTS.md`, "Documentation", says; `src/PackageReadme.md` gains a
    sentence on batches.
  - The guide's "Upgrading from 0.4", beside "Upgrading from 0.3": every package updated together; 0.4 and 0.5 share
    schema version 2; a rollback needs nothing in the database; a third-party store implements the two new members.
  - `CHANGELOG.md` 0.5.0: what is new; the changes of the public contract, the two required
    members of `IWorkStore`; that the schema stays at version 2; "Upgrading from 0.4", pointing to the guide; the
    supported versions.
  - `<Version>` is `0.5.1-dev`; this document removed, what it delivered in the product documentation; the open
    questions gone through with the owner.
  - The technical writer reads the whole documentation a second time, beside the reviewer.
  - `v0.5.0` tagged by decision 1f, and the packages on nuget.org (AC11).
- **Out of scope.** Any change of behavior or of the contract.
