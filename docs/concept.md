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
  work becomes due, and on their own at the earliest due time they know. There is no fixed polling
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
| Batch | The items of one call of a batch handler. The bounded batches in which retention deletes are another use of the word, and the requests of one batch enqueue are a third |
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
2. **New work wakes a worker.** After commit the application calls `WakeAsync` once or uses
   its own integration. Each queue with work requested now or with an elapsed delay gets
   one signal through Moltaro.Signals. For future work only, the client schedules the earliest
   wake so a sleeping worker can learn of a shorter deadline before its idle bound.
   An application may also wake a queue immediately without an enqueue, for work that another
   process committed. The library never commits or rolls back a transaction the application began.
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
  the effects of their single enqueues in request order;
  - lock its keys in key order, so that two such commands, or one and a write of the outcomes of
    a batch, never wait for each other in a cycle;
  - on MySQL at REPEATABLE READ or SERIALIZABLE, the gap locks of its enqueues can still end one
    of them as a deadlock victim, which the caller retries;
- claim many items in one claim, and say in the same round trip, from the claim's now, when the
  queue's next waiting item falls due and how long until the next report;
- heartbeat;
- complete, retry, give up and release with a delay, all fenced;
  - a give-up that makes an item dead writes its pending report;
- write the outcomes of a batch, any mix of them, in one command, each fenced on its own;
  - return the next waiting time and whether a report is due in that command;
  - lock its items in key order, so that two such commands, or one and an enqueue of the batch's
    keys in key order, never wait for each other in a cycle;
- begin a transaction for a handler, under the queue's option `HandleInTransaction`, and run
  the fenced writes in it, or in a transaction of its own;
  - a write in a transaction that the session has left fails;
- requeue;
- take the due reports of dead items, and complete a report;
- the earliest due time;
- apply the schema where it is missing or older;
- check the database: the schema's version and the settings the provider needs;
- delete expired items in a batch.

It ships the schema of the core's tables as a script per version, the first creating the tables
and each later one bringing the version before it up, and applies the scripts that a database
lacks. An application with a migration tool of its own applies the scripts with that tool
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
| D14 | The public contract follows semantic versioning from 1.0 | Consumers can update within a major version without incompatible API changes |
| D15 | Packages on nuget.org, published by GitHub Actions from a version tag through Trusted Publishing; releases are regular versions | Free, no token to restore, no stored secret |
| D16 | KISS: the scope is durable background work; requests outside it are declined or noted as planned | The value is a small library a team can read and trust |
| D17 | Every dead item is reported to its queue's handler, at least once, from a pending report that the give-up writes in the database; a worker takes due reports as it claims items, without a backoff, a limit or a read API of its own | An application learns of every dead item, also one given up without running its handler or while no worker ran, and keeps its own records of failed work without reading the library's tables |
| D18 | A worker may hand up to `BatchSize` claimed items, a batch, to one call of a batch handler; it never waits to fill a batch, and never runs one under `HandleInTransaction`. The rest of the decision is below the table | One claim share, one call and one outcome command per item cost more than the work of many small items |

**The rest of D18:**

- Each item keeps its own lease, fence and result, and the outcomes of a batch are written in one
  command, each fenced on its own.
- A throw, or a result list that does not fit the items, fails every item of the batch, each with
  the backoff of its attempt: items that fail together share a backoff where their attempts match
  and may die together, as they may when their worker dies, so a handler isolates a bad item by
  returning a result for each.
  - Why: the library cannot tell which item a throw belongs to, so it fails them all, and the
    attempt limit ends a batch that keeps failing.
- A batch enqueue writes many requests, of any queues and shapes, in one command, with the effects
  of the single enqueues in request order, though not their ids or claim order.
  - Why: likewise, one command per enqueued item costs more than its write when one change of an
    application needs many items, such as one for each consumer of the change.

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
which each provider's test project runs on its real database. "Unit" is a test of
`Moltaro.Work.Tests` outside `Policy`, which runs the worker or the client over a double of the
store. The tests of each rule are listed under the table.

| Rule | Held by |
| --- | --- |
| 1. Enqueue is transactional | Conformance, `EnqueueConformance`, `BatchEnqueueConformance` and `ClaimsConformance`: a rolled-back enqueue or batch leaves nothing, and a committed one leaves its items, which are claimable |
| 2. New work wakes a worker | Conformance, `WorkerConformance`: a commit and its wake start the handler, and so does a wake of its queue without an enqueue. Conformance, `EnqueueConformance`, and unit, `BatchEnqueueTests`: immediate requests signal once per queue. `WakeTests` and `WorkerConformance` cover delayed signals and earlier deadlines |
| 3. Waiting is bounded without polling | Policy, `WaitDeadlineTests` and `WaitStateTests`: the wait is the shorter of the next due time and the idle bound. Conformance, `WorkerConformance`, `RetriesConformance`, `DeferConformance`, `ClaimsConformance` and `ScopesConformance`: no statement while idle, a claim says the next due time, and a busy worker hands that time on once |
| 4. A claim is exclusive | Conformance, `ClaimsConformance`: many claimers at once never return one item twice |
| 5. Every write of a holder is fenced | Conformance, `ClaimsConformance`, `RetriesConformance`, `HandlerTransactionConformance` and `BatchOutcomesConformance`: every write with a reclaimed fence is refused, also in the handler's transaction and in the outcomes of a batch |
| 6. A lease is kept alive while the handler runs | Conformance, `ClaimsConformance`, `WorkerConformance` and `BatchWorkerConformance`: heartbeats keep the leases of an item or a batch until the attempt timeout, and an ended lease counts the attempt. Policy, `LeasePolicyTests`: the lease's end |
| 7. Failure is retried, then given up | Policy, `AttemptPolicyTests`: the delay of each attempt, the give-up after the limit and a defer at any attempt. Unit, `BatchWorkerTests`: a failed batch fails every item. Conformance, `RetriesConformance` and `DeferConformance`: retry, dead item, requeue, and a defer that never makes an item dead |
| 8. Retry state lives in the item | Conformance, `RetriesConformance`: a new store and a new worker continue the attempts |
| 9. At least once | Conformance, `ClaimsConformance`: only the current holder completes an item. `HandlerTransactionConformance`: the handler's writes in its transaction commit with its outcome, or are rolled back. Policy, `AttemptPolicyTests`: the outcome is written in the handler's transaction only after a result |
| 10. Scope serializes | Conformance, `ScopesConformance` and `BatchWorkerConformance`: no claim while an item of the scope is held, also under concurrent claimers and in a batch |
| 11. Nothing grows forever | Conformance, `RetentionConformance`: bounded batches, never an item that is not finished or dead. Policy, `WaitDeadlineTests`: the wait includes the next expiry |
| 12. The database's clock decides | The review of the SQL: every comparison of a due time or a lease end uses the database's time function, and no provider sends a time of the worker |
| 13. A dead item is reported | Conformance, `DeadReportsConformance`: each way an item dies is reported with its reason, at least once, and a due report takes its turn on a lane. Policy, `WaitDeadlineTests` and `WaitStateTests`: the wait includes the next report |

<details><summary>Tests of rule 1, enqueue is transactional</summary>

- `EnqueueConformance`
  - `After_a_rolled_back_enqueue_the_same_key_is_added_again`
  - `After_a_committed_enqueue_the_same_key_coalesces_into_its_item`
- `BatchEnqueueConformance`
  - `A_batch_in_a_rolled_back_transaction_leaves_nothing`
  - `Requests_of_every_shape_and_every_value_have_the_effects_of_their_single_enqueues`
  - `Requests_of_one_key_in_one_call_have_the_effects_of_their_single_enqueues_in_request_order`
- `ClaimsConformance`
  - `A_committed_item_is_claimable`

</details>

<details><summary>Tests of rule 2, new work wakes a worker</summary>

- `WorkerConformance`
  - `A_commit_and_its_wake_start_the_handler_without_moving_a_clock`
  - `A_delayed_commit_costs_no_early_claim_and_wakes_another_client_before_its_idle_bound`
  - `A_delayed_enqueue_that_unlocks_due_work_signals_at_commit`
  - `An_idle_check_learns_a_delayed_commit_and_retires_the_local_signal`
  - `A_repeated_log_key_in_a_batch_does_not_schedule_a_wake_for_the_dropped_request`
  - `An_item_whose_wake_reached_nobody_starts_after_another_clients_wake_of_its_queue_without_moving_a_clock`
- `EnqueueConformance`
  - `The_wake_after_the_commit_signals_the_member_of_each_queue_enqueued_into_once_per_queue`
- `BatchEnqueueTests`
  - `A_wake_after_a_batch_sets_the_signal_of_each_of_its_queues_once`
- `WakeTests`
  - `A_commit_signals_only_when_its_delay_has_elapsed`
  - `A_delay_that_elapsed_before_commit_signals_immediately`
  - `A_batch_and_single_enqueues_share_the_earliest_wake_of_each_queue`

</details>

<details><summary>Tests of rule 3, waiting is bounded without polling</summary>

- `WaitDeadlineTests`
  - `With_a_free_lane_and_nothing_claimable_the_worker_waits_its_idle_bound`
  - `With_a_free_lane_the_worker_waits_until_a_claimable_time_that_is_its_idle_bound_away`
  - `With_a_free_lane_a_claimable_time_beyond_the_idle_bound_waits_the_idle_bound`
- `WaitStateTests`
  - `A_look_sets_the_claimable_time_and_the_idle_bound_from_its_own_now`
  - `Without_a_free_lane_the_worker_hands_on_once_at_the_next_due_time_its_claim_found`
- `WorkerConformance`
  - `An_idle_worker_sends_no_statement_before_its_idle_bound_and_one_then`
  - `A_due_item_locked_by_an_open_transaction_costs_no_statement_until_that_transaction_ends`
  - `Two_workers_of_one_lane_each_share_a_commit_of_three_items_without_waiting_for_an_idle_bound`
  - `A_later_due_time_that_a_claim_filling_the_lanes_leaves_is_handed_on_at_that_time_once`
  - `A_worker_that_a_hand_on_woke_and_whose_claim_fills_its_lanes_hands_on_the_next_due_time`
  - `A_worker_that_stops_before_a_due_time_that_only_it_knows_hands_that_time_on_and_one_that_knows_none_sets_nothing`
- `RetriesConformance`
  - `A_retried_item_due_after_an_item_that_fills_the_one_lane_wakes_another_member_at_its_due_time_once`
- `DeferConformance`
  - `A_deferred_item_due_after_an_item_that_fills_the_one_lane_wakes_another_member_at_its_due_time_once`
- `ClaimsConformance`
  - `A_claim_says_how_long_until_the_earliest_waiting_item_that_was_not_due_falls_due`
- `ScopesConformance`
  - `A_scoped_claim_counts_no_item_of_a_held_scope_or_of_a_scope_it_took`

</details>

<details><summary>Tests of rule 4, a claim is exclusive</summary>

- `ClaimsConformance`
  - `Many_claimers_at_once_never_return_one_item_twice`

</details>

<details><summary>Tests of rule 5, every write of a holder is fenced</summary>

- `ClaimsConformance`
  - `The_heartbeat_and_the_completion_of_a_holder_whose_item_was_claimed_again_are_refused`
- `RetriesConformance`
  - `A_retry_a_give_up_a_release_or_a_defer_with_a_reclaimed_fence_is_refused_and_writes_nothing`
- `HandlerTransactionConformance`
  - `A_result_of_a_holder_whose_lease_was_reclaimed_is_refused_and_rolled_back_with_the_handlers_write`
  - `A_session_that_the_server_ended_before_the_outcome_fails_the_outcomes_write_and_the_attempt_is_counted`
  - `A_transaction_that_the_handler_committed_before_the_outcome_fails_the_outcomes_write_and_the_attempt_is_counted`
- `BatchOutcomesConformance`
  - `A_claim_whose_fence_no_longer_holds_is_refused_and_the_other_outcomes_of_its_batch_are_written`
  - `The_batch_of_an_old_holder_after_a_takeover_is_refused_and_changes_nothing`
  - `Each_outcome_alone_leaves_the_rows_of_its_single_write`
  - `Two_batches_over_one_reclaimed_pair_in_opposite_orders_both_commit`
  - `A_batch_claimed_out_of_key_order_and_a_caller_that_enqueues_its_keys_in_key_order_both_commit`

</details>

<details><summary>Tests of rule 6, a lease is kept alive while the handler runs</summary>

- `ClaimsConformance`
  - `A_heartbeat_moves_the_lease`
  - `An_item_whose_lease_ended_is_claimed_again_as_its_next_attempt_with_a_new_fence`
- `WorkerConformance`
  - `A_handler_that_outlives_the_lease_keeps_its_item_through_its_heartbeats`
  - `At_its_attempt_timeout_an_attempt_has_its_token_cancelled_and_its_lease_renewed_no_more`
- `BatchWorkerConformance`
  - `The_leases_of_a_batch_of_50_are_renewed_by_one_heartbeat_command_per_interval`
  - `A_claim_whose_own_lease_ended_cancels_the_call_and_the_failure_counts_the_attempt_of_every_item`
  - `A_claim_of_a_batch_that_another_store_took_cancels_the_call_and_the_other_claims_are_released_but_a_completion`
- `LeasePolicyTests`
  - `A_lease_ends_its_duration_after_its_renewal_was_sent`

</details>

<details><summary>Tests of rule 7, failure is retried, then given up</summary>

- `AttemptPolicyTests`
  - `The_retry_of_the_first_attempt_waits_the_first_delay`
  - `The_delay_doubles_after_each_further_attempt`
  - `The_delay_stops_at_the_longest_delay`
  - `A_retry_at_the_limit_is_given_up`
  - `A_defer_is_deferred_at_the_first_attempt_at_the_limit_and_once_the_stop_began`
  - `At_the_stop_every_claim_is_releasing`
  - `After_a_refusal_before_the_timeout_a_claim_whose_lease_holds_is_releasing`
  - `After_a_refusal_before_the_timeout_a_claim_whose_own_lease_ended_is_not_releasing`
- `BatchWorkerTests`
  - `A_batch_that_fails_fails_every_item_with_the_backoff_of_its_own_attempt_and_gives_one_at_its_limit_up`
- `RetriesConformance`
  - `A_retried_item_is_due_again_after_its_delay_as_its_next_attempt`
  - `A_handler_that_gives_up_makes_its_item_dead_at_once_with_its_reason`
  - `A_failure_at_the_attempt_limit_is_reported_as_Dead_with_the_exception_and_its_text`
  - `A_given_up_item_is_dead_until_a_requeue_makes_it_waiting_with_its_attempts_from_zero`
- `DeferConformance`
  - `The_claim_after_a_defer_has_the_number_of_the_attempt_that_deferred`
  - `An_item_deferred_at_the_attempt_limit_and_more_times_than_the_limit_stays_waiting_and_never_dead`

</details>

<details><summary>Tests of rule 8, retry state lives in the item</summary>

- `RetriesConformance`
  - `A_new_store_continues_the_attempts_and_the_delay_of_an_item`
  - `A_new_worker_continues_the_attempts_of_an_item_and_gives_it_up_at_its_limit`

</details>

<details><summary>Tests of rule 9, at least once</summary>

- `ClaimsConformance`
  - `Of_two_holders_of_one_item_only_the_current_one_completes_it`
- `HandlerTransactionConformance`
  - `A_completion_commits_with_the_handlers_write_and_another_connection_sees_neither_before`
  - `A_retry_commits_with_the_handlers_write_and_the_item_waits_its_backoff_with_the_reason`
  - `A_give_up_commits_with_the_handlers_write_and_the_item_is_dead_with_the_reason_and_its_report`
  - `A_defer_commits_with_the_handlers_write_and_the_item_waits_its_delay_with_the_attempt_given_back`
  - `A_result_of_a_holder_whose_lease_was_reclaimed_is_refused_and_rolled_back_with_the_handlers_write`
  - `A_handler_that_throws_or_returns_null_after_its_write_has_it_rolled_back_and_its_failure_counted`
- `AttemptPolicyTests`
  - `The_outcome_is_written_in_the_handlers_transaction_only_with_the_option_a_result_and_no_failed_enqueue`

</details>

<details><summary>Tests of rule 10, scope serializes</summary>

- `ScopesConformance`
  - `No_item_is_claimed_while_another_item_of_its_scope_is_held`
  - `Concurrent_claimers_never_hold_two_items_of_one_scope_at_once`
- `BatchWorkerConformance`
  - `A_claim_of_a_scoped_queue_takes_one_item_per_scope_into_its_batch`

</details>

<details><summary>Tests of rule 11, nothing grows forever</summary>

- `RetentionConformance`
  - `A_delete_removes_expired_items_in_batches_of_at_most_its_count`
  - `A_delete_never_removes_an_item_that_waits_or_is_held`
- `WaitDeadlineTests`
  - `With_a_free_lane_an_expiry_before_the_claimable_time_is_the_deadline`

</details>

<details><summary>Tests of rule 13, a dead item is reported</summary>

- `DeadReportsConformance`
  - `A_give_up_by_the_handler_and_a_failure_at_the_attempt_limit_are_reported_with_their_reasons`
  - `An_item_dead_at_a_claim_beyond_the_attempt_limit_is_reported_once_as_last_claimed_with_the_reason_of_that_claim`
  - `A_report_that_throws_is_taken_again_after_its_lease_until_a_call_succeeds_and_each_failure_raises_Failed_with_its_item`
  - `A_dead_item_whose_report_no_worker_completed_is_reported_by_the_next_worker`
  - `Many_takers_at_once_never_return_one_report_twice_within_its_lease`
  - `A_coalescing_item_revived_at_its_give_up_gets_no_report`
  - `A_requeued_items_report_is_dropped_by_the_next_take_and_its_next_death_is_reported_with_the_fence_of_its_claim`
  - `A_report_whose_dead_item_retention_deleted_is_dropped_by_the_next_take`
  - `A_claim_says_whether_a_report_of_its_queue_was_due`
  - `A_report_due_when_the_worker_starts_takes_its_turn_after_the_first_item_while_claims_keep_the_one_lane_full`
  - `A_report_that_another_store_leaves_while_claims_keep_the_one_lane_full_takes_its_turn_after_the_next_item`
- `WaitDeadlineTests`
  - `With_a_free_lane_a_report_time_before_the_claimable_time_and_the_expiry_is_the_deadline`
- `WaitStateTests`
  - `A_look_sets_the_report_time_from_its_own_now`

</details>

**Performance targets.** A target that is exact is asserted by a test; a time is measured by a
measurement program, never by a gating test:
- an item that falls due starts within one second (measured);
- new work starts within a wake-up (measured);
- once awake, an idle worker processes one short item or a batch in two store requests,
  including transaction control and excluding connection resets, handler work and timed maintenance
  (asserted on each provider);
- a batch of up to 50 items costs one claim and one outcome command, and its leases one heartbeat
  per interval (asserted);
- a batch enqueue of up to 1,000 requests costs one command (asserted);
- an idle queue sends no statement between its due times (asserted).

**Observability.** `System.Diagnostics.Metrics` per queue:
- depth;
- the age of the oldest due item;
- the number of dead items a queue keeps, exact up to 10,000; 10,001 means more than 10,000;
- claims, completions, retries, deferrals and the items that die.
