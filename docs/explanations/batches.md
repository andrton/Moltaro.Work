# How a worker runs a batch

An explanation for a developer who uses the library, not a specification. The rules are
decision D18 of [concept §6](../concept.md#6-decisions) and [concept §3, "Rules"](../concept.md#rules)
1, 2, 4, 5, 6 and 7; how an application uses a batch handler is the guide's
[Batch handlers](../guide.md#batch-handlers), and how it enqueues a batch is the guide's
[A batch enqueue](../guide.md#a-batch-enqueue); what the outcome command and the batch enqueue do
to each item is [the provider contract](../storage.md#the-provider-contract). An animated version
of this page is [batches.html](https://andrton.github.io/Moltaro.Work/explanations/batches.html).

Every step below is held by a test of the core, which runs without a database, or by a case of
the conformance suite, which each provider passes on its real database.

## The idea

> A worker claims items for all its free lanes at once, hands each lane a batch of them in one
> call, and writes the outcomes of a batch in one command. Each item keeps its own lease, fence
> and result, so a batch saves statements and changes nothing that an item relies on.

Nothing waits to fill a batch: a call gets what was claimable together. A throw fails every item
of its batch, because the library cannot tell which item it belongs to; a handler that returns a
result for each item decides each item on its own. The third case of this page,
[A batch enqueue](#a-batch-enqueue), follows the other side: an application that enqueues many
items, of any queues and shapes, in one command of its own transaction.

## The parts

- **Batch handler.** An `IWorkBatchHandler`: one call gets up to `BatchSize` items and returns
  one result per item, in the items' order.
- **Claim.** One statement that asks for the worker's free lanes times its `BatchSize` items.
  Each item it takes gets a fence of its own and a lease of its own.
- **Batch.** The items of one call: at most `BatchSize` items of one claim, in the claim's order,
  on one lane.
- **Heartbeat.** One command per heartbeat interval that renews the lease of every item the
  worker holds, each with its own fence: at most `Lanes` × `BatchSize`, which is at most 1,000.
- **Outcome command.** One command per batch that writes the outcome of every item, any mix of
  kinds, each with its own claim's fence and each as its single write would, and returns one flag
  per outcome: written or refused.
- **Releasing.** What the worker does after its stop began, or after a heartbeat refused a claim
  of the batch before the attempt timeout: a `Completed` completes, a `Defer` defers, and any other
  result, a throw included, releases its item with its attempt given back.

## Step by step

The steps follow a log queue of changes of order lines, with a lease of 30 seconds, a heartbeat
every 10 seconds, an attempt timeout of one minute and a backoff of five minutes. Worker W has two
lanes and a `BatchSize` of 3; worker B, another worker of the queue, has one lane, a `BatchSize`
of 1, so its claim asks for one item, and an idle bound of 30 seconds. A claim that fills its
lanes and finds more hands the queue's signal on, so the steps let B take an item of W only while
both of W's lanes run: a free lane of W would claim the rest. Steps 1 to 7 follow one claim from
the claim to the outcomes, with a refused claim among the written ones; steps 8 to 11 follow a
batch of which another claim took an item while its call ran. Times are the database's; in steps
9 to 11 W's clock is a minute behind it.

1. **One claim for every free lane.** At 10:00:00 a transaction commits five changes, `c1` to
   `c5`, and wakes the workers. W has two lanes free and a `BatchSize` of 3, so its claim asks for
   2 × 3 = 6 items, in one statement, and takes the five that are due. Each is held with a fence of
   its own, 1, at attempt 1, and with a lease of its own, to 10:00:30. B's claim comes a moment
   later and finds nothing. Held by
   `BatchWorkerTests.A_claim_asks_for_the_free_lanes_times_the_batch_size_and_splits_its_items_in_claim_order`
   and `BatchWorkerConformance.A_batch_of_any_size_and_any_mix_of_results_costs_one_claim_and_one_outcome_command`.
2. **The split into lanes.** W splits what the claim took, in the claim's order, into batches of
   at most 3: `c1`, `c2` and `c3` on lane 1, `c4` and `c5` on lane 2, the last batch the shorter.
   Each batch is one call of the handler on its lane; nothing waits to fill lane 2's batch. On a
   scoped queue the claim takes at most one item per scope, so no batch holds two items of one
   scope. Held by
   `BatchWorkerTests.A_claim_asks_for_the_free_lanes_times_the_batch_size_and_splits_its_items_in_claim_order`
   and `BatchWorkerConformance.A_claim_of_a_scoped_queue_takes_one_item_per_scope_into_its_batch`.
3. **A result per item, one command.** At 10:00:05 lane 1's call returns `Completed` for `c1`,
   `Retry` for `c2` and a `Defer` of 50 seconds for `c3`. W writes the three outcomes in one
   command, each with its own claim's fence and each as its single write would: `c1` is deleted,
   as a completed log item is; `c2` waits for the queue's backoff, its attempt counted; `c3` waits
   for its delay, to 10:00:55, with its attempt given back. The command returns a flag per
   outcome: all three written. Held by `BatchWorkerTests.Each_result_of_a_batch_is_written_on_its_own_in_one_outcome_command`,
   `BatchOutcomesConformance.Every_outcome_mixed_in_one_batch_leaves_the_rows_of_its_single_write`
   and `BatchOutcomesConformance.The_outcomes_of_a_batch_of_any_size_are_written_in_one_command`.
4. **One heartbeat for every lease.** At 10:00:10 lane 2's call still runs. One heartbeat renews
   the lease of every item that W holds, `c4` and `c5` here, each with its own fence, so both now
   end at 10:00:40. Held by
   `BatchWorkerConformance.The_leases_of_a_batch_of_50_are_renewed_by_one_heartbeat_command_per_interval`.
5. **The deferred item comes back on the free lane.** At 10:00:55 `c3` falls due. W knows that
   time from its own defer, and its free lane's claim asks for 1 × 3 = 3 items and takes `c3`,
   with fence 2, at attempt 1 again, because its defer gave the attempt back, and with a lease to
   10:01:25. Both of W's lanes now run. B, which learned the due time from its look at its idle
   bound, 10:00:30, claims a moment after W and finds nothing; its look then finds nothing
   claimable before its next idle bound, 10:01:25. Held by
   `WaitStateTests.A_retry_or_a_defer_after_a_claim_makes_the_claimable_time_the_earlier_of_the_two`
   and `DeferConformance.The_claim_after_a_defer_has_the_number_of_the_attempt_that_deferred`.
6. **The timeout ends the renewals, and B takes `c4`.** Lane 2's handler hangs and ignores its
   token. At 10:01:00 its call has run for the attempt timeout: W cancels the call's token and
   renews `c4` and `c5` no more, while its heartbeats still renew `c3`. Their leases, last renewed
   at 10:00:50, end at 10:01:20. No look tells a worker when a lease ends, so B's idle bound ends
   its wait at 10:01:25: its look finds the ended leases at once, and its claim takes one of the
   held items whose lease ended, which go before a waiting item: `c4`, with fence 2, at attempt 2.
   The claim filled B's one lane and found `c5` too, so B hands the queue's signal on, but neither
   of W's lanes is free: no claim takes `c5`. Held by
   `BatchWorkerTests.After_the_attempt_timeout_every_result_counts_and_a_throw_is_recorded_as_the_timeout`,
   `ClaimsConformance.The_next_claimable_time_is_never_a_lease_end_and_zero_once_a_lease_ended`
   and `ClaimsConformance.An_item_whose_lease_ended_is_claimed_again_as_its_next_attempt_with_a_new_fence`.
7. **A refused claim among the written ones.** At 10:01:28 lane 2's handler returns at last,
   `Completed` for `c4` and `c5`; after the timeout a result counts as usual. W writes both in one
   command. `c4` is held by B with fence 2, so its outcome is refused and changes nothing, and W
   reports it as `Refused`. `c5` is still held with fence 1: its lease ended, but no claim took it,
   so it completes. The fence, not the lease, decides. Held by
   `BatchOutcomesConformance.A_claim_whose_fence_no_longer_holds_is_refused_and_the_other_outcomes_of_its_batch_are_written`
   and `BatchOutcomesConformance.The_batch_of_an_old_holder_after_a_takeover_is_refused_and_changes_nothing`.
8. **A new batch.** Lane 1 completed `c3` at 10:01:35 and B completed `c4` at 10:01:40; the table
   shows only the new items. At 10:02:00 a transaction commits four more changes, `c6` to `c9`,
   and wakes the workers. W's claim asks for six items and takes the four, `c6`, `c7` and `c8` on
   lane 1 and `c9` on lane 2, each with fence 1, at attempt 1, its lease to 10:02:30. B's claim
   comes a moment later and finds nothing. The steps follow lane 1's batch. Held by
   `BatchWorkerTests.A_claim_asks_for_the_free_lanes_times_the_batch_size_and_splits_its_items_in_claim_order`.
9. **Another claim takes `c6`.** At 10:02:05 the database's clock steps a minute ahead, as after a
   correction of its time: only a database's clock ahead of the worker's lets another claim take an
   item before the worker's own count of its lease ends. By the database's clock the four leases
   have ended, while W's clock still counts them. At that moment, 10:03:05 by the database's clock,
   a transaction commits `c10` and wakes the workers. W has no free lane; B's claim takes one of the
   held items whose lease ended, which go before a waiting item: `c6`, with fence 2, at attempt 2,
   and hands the signal on, which finds no free lane either. W does not know it yet, and its calls
   run on. Held by
   `ClaimsConformance.An_item_whose_lease_ended_is_claimed_again_as_its_next_attempt_with_a_new_fence`
   and `ClaimsConformance.A_claim_takes_an_item_whose_lease_ended_before_a_waiting_item_that_was_due_earlier`.
10. **A refused heartbeat cancels the call.** At 10:02:10 by W's clock, W's heartbeat renews `c7`,
    `c8` and `c9`, whose claims still hold, and is refused `c6`. W cancels the token of lane 1's
    call at once; lane 2's call runs on. A heartbeat refused a claim of the batch before the
    timeout, so W is releasing: what the call returns now is written as at a stop, but for `c6`,
    whose own lease ended with the refusal. Held by
    `BatchWorkerTests.A_claim_that_a_heartbeat_refused_cancels_the_call_and_releases_the_others_while_a_completion_after_it_completes`,
    `AttemptPolicyTests.After_a_refusal_before_the_timeout_a_claim_whose_lease_holds_is_releasing`
    and `AttemptPolicyTests.After_a_refusal_before_the_timeout_a_claim_whose_own_lease_ended_is_not_releasing`.
11. **The other claims released.** The handler stops at its token and throws. One command writes
    the batch's outcomes: `c6`'s, a counted failure, is refused by the fence, and `c7` and `c8`
    are released, waiting again at once with the attempts they had before the claim, so the
    cancelled call costs them nothing. A `Completed` or a `Defer` that the handler returned would
    have been written as such. A release after a refusal hands no signal on: the lane it freed
    looks, and claims `c10`, `c7` and `c8`, in the order of their due times. Held by
    `BatchWorkerConformance.A_claim_of_a_batch_that_another_store_took_cancels_the_call_and_the_other_claims_are_released_but_a_completion`
    and `BatchWorkerTests.A_release_after_a_refusal_hands_nothing_on`.

The worker's cases are in `src/Moltaro.Work.Tests`, in `Workers/BatchWorkerTests.cs`,
`Policy/AttemptPolicyTests.cs` and `Policy/WaitStateTests.cs`. The conformance cases are in
`src/Moltaro.Work.TestSupport/Conformance`, in `BatchOutcomesConformance`,
`BatchWorkerConformance`, `ClaimsConformance` and `DeferConformance`, and run in each provider's
test project.

## When a batch fails or is cut short

- **A throw fails every item.** An exception, a `null` list, a list of another length than the
  batch and a `null` element fail every item of the batch, each as a single attempt's failure: a
  retry after the backoff of its own attempt, or dead at the attempt limit. Held by
  `BatchWorkerTests.A_batch_that_fails_fails_every_item_with_the_backoff_of_its_own_attempt_and_gives_one_at_its_limit_up`.
- **An item beyond its attempt limit** is given up in the outcome command without the handler,
  and a batch of only such items calls no handler. Held by
  `BatchWorkerTests.An_item_beyond_its_attempt_limit_is_given_up_in_the_outcome_command_without_the_handler`
  and `BatchWorkerTests.A_batch_of_items_beyond_their_attempt_limit_alone_calls_no_handler`.
- **A lease that ended without a refusal** cancels the call too, but the worker is not releasing:
  if the handler then throws, every item of the batch spends an attempt. Held by
  `BatchWorkerTests.A_lease_of_a_batch_that_ended_cancels_the_call_and_a_throw_then_counts_the_attempt_of_every_item`
  and `BatchWorkerConformance.A_claim_whose_own_lease_ended_cancels_the_call_and_the_failure_counts_the_attempt_of_every_item`.
- **A refusal before the timeout** releases the batch's other claims also when the handler ends
  after the timeout. Held by
  `BatchWorkerTests.A_refusal_before_the_timeout_releases_the_others_also_when_the_handler_ends_after_the_timeout`.
- **A stop** releases a running batch but for a `Completed` and a `Defer`, and hands the queue's
  signal on once per batch it released. Held by
  `BatchWorkerTests.A_stop_releases_a_running_batch_but_for_a_completion_and_a_defer`,
  `BatchWorkerTests.A_stop_hands_the_signal_on_once_per_batch_it_released` and
  `BatchWorkerConformance.A_stop_releases_the_batch_with_the_attempts_given_back_and_hands_the_signal_on_once`.
- **An outcome command that fails** writes nothing: the worker raises `Failed` once, and every
  item of the batch waits for its lease. Held by
  `BatchWorkerTests.A_failed_outcome_command_raises_Failed_once_and_no_AttemptEnded`.

## A batch enqueue

> An application enqueues many items, of any queues and shapes, with one call in its own
> transaction, and the store writes them in one command. The items are those that the single
> enqueues of the requests would leave, one after another in request order; they exist only if
> the transaction commits, and the wake after the commit sets the signal of each queue once.

The steps follow the frame of sample 17. At 10:05:00 a transaction T of the application changes
line 3 of order 17 and calls `WorkTransaction.EnqueueAsync` with four requests, in this order:

- `r1`: the order's summary, of the coalescing queue `order-summaries`, key `order-17`, due in 30
  seconds;
- `r2` and `r3`: two notices of the change, of the log queue `order-notices`, each with its
  payload, one to the customer and one to the warehouse;
- `r4`: the order's summary again, key `order-17`, due now.

1. **Every request checked, nothing sent.** The call checks the requests in their order, each as
   a single enqueue checks its arguments: `r1` and `r4` have a key and no payload, as their
   coalescing queue needs; `r2` and `r3` a payload, as their log queue needs. A request that broke
   a check would refuse the whole call with the single enqueue's exception, its `ParamName`
   `requests` and a message that names the request's index; nothing would be sent, and T would
   stay open for enqueues. All four pass. Held by
   `BatchEnqueueTests.A_request_that_breaks_a_check_of_the_single_enqueue_is_refused_as_the_single_enqueue_refuses_it`
   and `BatchEnqueueTests.A_batch_refused_by_a_check_of_a_request_leaves_the_transaction_open_for_enqueues`.
2. **One command in the caller's transaction.** The call hands the four requests, unchanged, to
   the store, which writes them in one command on T's connection. It folds `r4` into `r1`, the
   first request of key `order-17`: `r1` writes the summary's item once, with the earlier of the two
   due times, 10:05:00. The store writes the rows that may be locked in the order of their queues
   and keys; the notices, without a key, add new rows. The items are written in T and not
   committed, so no worker sees them. Held by
   `BatchEnqueueTests.Valid_requests_reach_the_store_unchanged_in_one_call_and_its_results_are_returned_in_their_order`
   and `BatchEnqueueConformance.A_batch_enqueue_of_any_size_with_a_revive_among_its_requests_is_one_command`.
3. **The results of the single enqueues, in request order.** The command returns one result per
   request, in their order: `r1` `Added`, item 43; `r2` `Added`, item 41; `r3` `Added`, item 42;
   `r4` `Coalesced`, item 43, as a second single enqueue of `order-17` would give, with its earlier
   due time kept. A second request of a log or run key would give `KeyActive`, and its payload be
   dropped. The ids need not follow the request order: here the store wrote the notices first, in
   the order of the queues' names. Held by
   `BatchEnqueueConformance.Requests_of_one_key_in_one_call_have_the_effects_of_their_single_enqueues_in_request_order`,
   `BatchEnqueueConformance.Requests_of_every_shape_and_every_value_have_the_effects_of_their_single_enqueues`
   and `BatchEnqueueConformance.Each_result_names_the_item_of_its_request_beside_a_concurrent_batch`.
4. **The commit.** At 10:05:01 the application commits T: line 3 and the three items exist
   together, and the items are due. Had T rolled back, the batch would have left nothing, as its
   single enqueues would. Held by
   `BatchEnqueueConformance.A_batch_in_a_rolled_back_transaction_leaves_nothing`.
5. **One wake per queue.** `WakeAsync` after the commit sets the signal of `order-summaries` once
   and the signal of `order-notices` once: two signals for four requests. The workers of each
   queue wake and claim. Held by
   `BatchEnqueueTests.A_wake_after_a_batch_sets_the_signal_of_each_of_its_queues_once`.

When a batch enqueue fails or meets an item that exists:

- **A failed command** reaches the caller through the task, as the driver's error, as for a single
  enqueue. T then takes no more enqueues, a wake sets nothing, and the application rolls T back;
  where the database undid the failed statement alone, the call's other writes stand until then.
  Held by
  `BatchEnqueueTests.A_batch_whose_task_faulted_or_was_cancelled_closes_the_transaction_to_further_enqueues`
  and `BatchEnqueueTests.A_wake_after_a_batch_whose_task_faulted_sets_nothing`.
- **A cancelled token** ends a batch that waits for a lock as cancelled. Held by
  `BatchEnqueueConformance.A_batch_that_waits_for_a_lock_ends_cancelled_when_its_token_is_cancelled`.
- **A key whose item exists** gets what its single enqueue would get in the item's state, and a
  dead coalescing item is revived, `Added`, as by a single enqueue. Held by
  `BatchEnqueueConformance.Requests_of_keys_whose_items_exist_in_every_state_have_the_effects_of_their_single_enqueues`
  and `BatchEnqueueConformance.A_dead_coalescing_item_is_revived_by_a_batch_as_by_a_single_enqueue`.

The cases of the batch enqueue are in `src/Moltaro.Work.Tests`, in `Enqueue/BatchEnqueueTests.cs`,
which runs without a database, and in `BatchEnqueueConformance` of
`src/Moltaro.Work.TestSupport/Conformance`, which runs in each provider's test project.

## The lock order

The outcome command locks the items of its batch in an order of its own, whatever the order of
the batch: the items with a key in key order, then those without a key in id order; after every
item, the scope rows and the reports of the items it wrote, in an order that no other statement of
the library inverts. So two outcome commands over the same items never wait for each other in a
cycle, and neither do an outcome command and a caller's transaction that enqueues the batch's keys
in key order. A caller's transaction that enqueues several keys of a held batch out of key order can
deadlock with the outcome command. The database then ends one of the two: the caller's transaction,
whose enqueue fails with the driver's deadlock error and which the caller retries, or the outcome
command, which writes nothing and leaves the batch to its leases. Held by
`BatchOutcomesConformance.A_batch_claimed_out_of_key_order_and_a_caller_that_enqueues_its_keys_in_key_order_both_commit`,
`BatchOutcomesConformance.Two_batches_over_one_reclaimed_pair_in_opposite_orders_both_commit` and
`BatchOutcomesConformance.Two_batches_over_one_reclaimed_pair_without_a_key_in_opposite_orders_both_commit`.

A batch enqueue locks the keys of its requests in key order too, whatever the request order, each
as its single enqueue locks it. So two batch enqueues over shared keys never wait for each other in
a cycle, and neither do a batch enqueue and an outcome command; on MySQL at REPEATABLE READ or
SERIALIZABLE, the gap locks that [storage](../storage.md#mysql) describes can still end one of them
as a deadlock victim (1213), which the caller retries. A transaction that enqueues the same
keys in another order, such as by single enqueues out of key order, can deadlock with it, as with
another transaction's single enqueues. Held by
`BatchEnqueueConformance.Two_batch_enqueues_of_shared_keys_in_opposite_orders_both_commit`,
`BatchEnqueueConformance.A_batch_enqueue_and_a_batch_outcome_over_the_same_keys_both_commit` and
`BatchEnqueueConformance.Many_new_keys_that_concurrent_transactions_enqueue_in_batches_at_the_default_isolation_all_commit`.

## What an application can rely on

- **Each item on its own.** Every item of a batch keeps its own lease, fence and result, and its
  outcome leaves the rows that its single write leaves, its report and its scope row included.
  Held by `BatchOutcomesConformance.Each_outcome_alone_leaves_the_rows_of_its_single_write`.
- **Fewer statements.** A batch of any size and any mix of results costs one claim and one
  outcome command, and its leases one heartbeat per interval. A worker of `BatchSize` 1 sends as
  many statements as a worker on `IWorkHandler`. A batch enqueue of up to 1,000 requests costs
  one command.
- **The single enqueues, in one command.** A batch enqueue leaves the items and gives the results
  that its single enqueues would, one after another in request order; only the ids of new items,
  and so their claim order, may differ.
- **One holder at a time.** A claim that another claim took is refused in the outcome command and
  changes nothing; the batch's other outcomes are written.
- **No lock of the library across a call.** The claim and the outcome command are short
  transactions of the store's own; while the call runs, each item is protected by its lease and
  its fence alone.
- **Events and reports per item.** `AttemptEnded`, the log lines and the counters come for each
  item of a batch, and `HandleDeadAsync` for each dead item, one report per lane.
