# How a worker wakes without polling

An explanation for a developer who uses the library, not a specification. The rules are
[concept §3, "Rules"](../concept.md#rules) 2, 3, 11 and 13 and decisions D7 and D17, and every case in
which a worker sends a statement while nothing is due is in
[What waiting costs](../storage.md#what-waiting-costs). An animated version of this page is
[waking.html](https://andrton.github.io/Moltaro.Work/explanations/waking.html).

Every step below is held by a test of the worker's pure wait state, which runs without a
database, and most also by a case of the conformance suite, which runs on each database.

## The idea

> A worker waits for its queue's signal, or until the earliest time it knows at which
> something becomes claimable, has a report to take or expires, and never longer than its idle
> bound. While it waits it sends no statement.

A commit and its `WakeAsync` set the queue's signal, so new work starts at once. A due time
the worker learned from its last look or claim wakes it at that time. The idle bound, one
minute by default, covers what neither tells it: a wake lost with a process that died, or a
holder that died with its lease. An application may also wake a queue without an enqueue, with
`WorkClient.WakeAsync`, so that work that another process committed without a wake does not
wait for the idle bound.

## The parts

- **Look.** One statement that asks the database how long until the queue next has an item
  to claim, how long until its next report of a dead item may be taken, and how long until an
  item expires. The worker adds each to its own now after the look. The idle bound counts from
  the last look.
- **Take.** One round trip that takes as many due reports of dead items as the worker has free
  lanes, each for a lease, and runs the handler's `HandleDeadAsync` for each on a lane.
- **Claim.** One statement that takes as many due items as the worker has free lanes, times its
  `BatchSize` for a batch handler, and says whether more is claimable, how long until the next waiting item falls due, and whether a
  report is due. The worker adds that time to its own now after the answer, so that no hand-on
  comes before the item falls due.
- **Wait state.** What the worker remembers between passes: the time of its last look, the
  times that look or a claim found, and a few marks that the steps below name. Each step of
  the worker's loop changes it by one transition of the internal type `WaitState`, which takes
  the time as input and is tested without a database.
- **Deadline.** What ends a wait when no signal comes first, with its kind: *Claimable*, to
  claim; *IdleBound*, to look; *HandOn*, to set the queue's signal for another worker;
  *Expired*, to delete a batch of expired items; and *Report*, to take due reports, only while a
  lane is free. `GetDeadline` chooses it.
- **Lanes.** The attempts and reports a worker runs at once; for a batch handler a lane runs one
  call with a batch of items, one attempt of each, as [How a worker runs a batch](batches.md)
  shows. A claim fills
  the lanes when it takes all the items it asked for. While a lane is free the worker waits for
  its signal with the deadline; while none is free it waits for an attempt or a report to end,
  with a timer for the deadline, and leaves the signal to another worker.

## Step by step

The steps follow worker 1, with one lane and an idle bound of one minute, and worker 2, a
second worker of the same queue. Times are by worker 1's clock.

1. **The first look.** Worker 1 starts at 10:00:00 and joins its queue's signal. Its first
   wait returns at once, so it claims, takes nothing, and looks. The look finds nothing
   claimable and nothing to expire (`Looked`), so the deadline is the idle bound, 10:01:00
   (*IdleBound*). Held by `WaitStateTests.A_look_sets_the_claimable_time_and_the_idle_bound_from_its_own_now`
   and `WaitDeadlineTests.With_a_free_lane_and_nothing_claimable_the_worker_waits_its_idle_bound`.
2. **An idle worker sends nothing.** Worker 1 waits for its signal until 10:01:00 and sends no
   statement meanwhile. At 10:01:00 no signal has come, so it looks once, and the next idle
   bound is 10:02:00: one statement per idle bound. Held by the same two tests and, on each
   database, by `WorkerConformance.An_idle_worker_sends_no_statement_before_its_idle_bound_and_one_then`.
3. **A look finds a due time.** At 10:01:10 an application commits `invoice-2`, due in 30
   seconds, and wakes the workers. Worker 1's claim takes nothing yet, and its look finds the
   item claimable in 30 seconds (`Looked`): the deadline is 10:01:40 (*Claimable*), within the
   idle bound. Held by `WaitDeadlineTests.With_a_free_lane_the_worker_waits_until_a_claimable_time_that_is_its_idle_bound_away`
   and `WorkerConformance.An_item_due_in_30_seconds_starts_once_the_clocks_of_the_database_and_the_worker_moved`.
4. **A commit and its wake.** At 10:01:20 an application commits `invoice-1`, due at once, and
   wakes the workers. The signal ends worker 1's wait, and its claim takes the item onto its
   lane. The claim's answer says that the next waiting item, `invoice-2`, falls due in 20
   seconds, which becomes the claimable time in place of the one known (`Claimed`), so 10:01:40
   stays known. With no lane free, the deadline becomes a hand-on at 10:01:40 (*HandOn*), which a
   timer waits for. Held by
   `WaitStateTests.A_claim_makes_the_next_due_time_it_found_the_claimable_time_in_place_of_the_one_known`,
   `ClaimsConformance.A_claim_says_how_long_until_the_earliest_waiting_item_that_was_not_due_falls_due`
   and `WorkerConformance.A_commit_and_its_wake_start_the_handler_without_moving_a_clock`.
5. **A due time while the lane is busy: a hand-on.** At 10:01:40 worker 1's lane still runs
   `invoice-1`, so it sets the queue's signal once (`HandOnReached`), and worker 2, which waits,
   claims `invoice-2`. Worker 1 now has no deadline: it waits for its attempt to end. Held by
   `WaitStateTests.A_hand_on_spends_its_claimable_time`,
   `WaitDeadlineTests.Without_a_free_lane_the_worker_hands_on_at_a_claimable_time_however_far_away`
   and `WorkerConformance.A_due_time_reached_while_the_lanes_of_a_worker_are_busy_wakes_another_member_once`.
6. **A claim that fills the lanes hands on.** `invoice-1` completed at 10:01:45, and the look
   after it found nothing more. At 10:02:00 a transaction commits three items and wakes the
   workers once. Worker 1's claim takes one, fills its lane and reports more claimable, so
   worker 1 sets the queue's signal, and worker 2 takes the next. The third goes to the first
   lane that frees, which claims at once because its last claim found more. The hand-on is the
   worker's own: the claim finds no later due time, so `Claimed` leaves no claimable time.
   Held by `WorkerConformance.Two_workers_of_one_lane_each_share_a_commit_of_three_items_without_waiting_for_an_idle_bound`.
7. **A due item that a transaction locks.** At 10:05:00 a look finds an item due now, and the
   claim at once after it takes nothing: an application's transaction has enqueued the item's
   key again and keeps its row locked. The next look finds it due again. A claimable time
   reached after such an empty claim counts as none (`Looked` after an empty claim), so worker
   1 waits for its signal or its idle bound, 10:06:00, instead of claiming again and again.
   The commit and its wake end the wait; a rollback is covered by the idle bound. Held by
   `WaitStateTests.A_look_that_returned_zero_again_after_an_empty_claim_waits_for_the_idle_bound`,
   `WaitDeadlineTests.After_an_empty_claim_behind_a_look_that_returned_zero_a_reached_claimable_time_counts_as_none`
   and `WorkerConformance.A_due_item_locked_by_an_open_transaction_costs_no_statement_until_that_transaction_ends`.
8. **A retry or a defer brings its own due time.** At 10:06:10 the handler of `invoice-5` asks
   for a retry, and worker 1 writes it with the queue's backoff of 10 seconds. The retry's due
   time, 10:06:20, becomes the claimable time when it is earlier than the one known
   (`DueAgain`), also when the freed lane claims at once, without a look. A handler's defer
   brings the due time of its delay the same way. Each claim also says how long until the
   queue's next waiting item falls due, so a worker whose claim fills its lanes knows that time
   without a look and hands it on at that time while no lane is free: that of a retry or a defer
   it wrote, of an item whose wake reached only it, or of one that another process wrote. A
   worker that a hand-on woke does the same, and a worker that stops hands on a due time that it
   knows. Held by
   `WaitStateTests.After_a_retry_or_a_defer_the_claimable_time_is_the_earlier_of_its_due_time_and_the_one_the_look_found`,
   `WaitStateTests.A_retry_or_a_defer_after_a_claim_makes_the_claimable_time_the_earlier_of_the_two`,
   `WaitStateTests.Without_a_free_lane_the_worker_hands_on_once_at_the_next_due_time_its_claim_found`,
   `RetriesConformance.A_failed_item_starts_again_after_its_backoff_by_the_database_clock_without_a_signal`,
   `RetriesConformance.A_retried_item_whose_workers_one_lane_another_item_keeps_busy_wakes_another_member_at_its_due_time_once`,
   `RetriesConformance.A_retried_item_due_after_an_item_that_fills_the_one_lane_wakes_another_member_at_its_due_time_once`,
   `DeferConformance.A_deferred_item_costs_no_statement_until_its_due_time_and_is_claimed_then_without_a_signal`,
   `DeferConformance.A_deferred_item_whose_workers_one_lane_another_item_keeps_busy_wakes_another_member_at_its_due_time_once`,
   `DeferConformance.A_deferred_item_due_after_an_item_that_fills_the_one_lane_wakes_another_member_at_its_due_time_once`,
   `WorkerConformance.A_later_due_time_that_a_claim_filling_the_lanes_leaves_is_handed_on_at_that_time_once`,
   `WorkerConformance.A_worker_that_a_hand_on_woke_and_whose_claim_fills_its_lanes_hands_on_the_next_due_time`
   and `WorkerConformance.A_worker_that_stops_before_a_due_time_that_only_it_knows_hands_that_time_on_and_one_that_knows_none_sets_nothing`.
9. **The look under a backlog.** A backlog keeps every claim of worker 1 filling its lane and
   finding more, so each freed lane claims at once, and no look comes. At 10:07:15 its last
   look, at 10:06:15, is an idle bound old (`IsLookIdleBoundOld`), so the claim that fills its
   lane hands on as in step 6 and is followed by a look. That look finds the backlog still due,
   which worker 1 hands on again at once (`HandOnReached`), and an item that expires at
   10:07:30, for which a timer waits (*Expired*). Held by
   `WaitStateTests.A_claim_that_filled_the_lanes_is_followed_by_a_look_once_the_last_look_is_an_idle_bound_old`,
   `WaitDeadlineTests.Without_a_free_lane_a_reached_claimable_time_is_handed_on_at_once`
   and `RetentionConformance.A_worker_whose_claims_keep_its_lanes_full_deletes_an_expired_item_at_most_an_idle_bound_late`.
10. **A full batch of deletes.** At 10:07:30 worker 1 deletes a batch of expired items, 1,000,
    its batch size, and looks. The look finds more expired items, so the next batch follows at
    once (`Deleted` after a full batch), after a hand-on of the backlog that the look finds too
    (`HandOnReached`). Held by
    `WaitStateTests.After_a_full_batch_the_next_delete_comes_at_the_expiry_its_look_found`,
    `WaitDeadlineTests.Without_a_free_lane_the_hand_on_wins_a_tie_with_the_expiry`,
    `RetentionConformance.A_worker_deletes_an_expired_item_at_its_expiry_without_a_signal` and
    `RetentionConformance.An_item_that_falls_due_during_a_busy_workers_delete_pass_after_a_look_that_found_nothing_claimable_is_handed_on`.
11. **A batch that took fewer.** The next batch deletes 200, fewer than its size, and the look
    at 10:07:31 still finds an expired item: a transaction keeps it locked. So no delete comes
    before 10:08:31, an idle bound after that look (`Deleted` after a batch that took fewer),
    and a later look does not move that time. The backlog that the look finds is handed on
    again (`HandOnReached`). Held by
    `WaitStateTests.After_a_delete_that_took_fewer_than_its_batch_the_next_waits_an_idle_bound_from_the_look_that_followed_it`,
    `WaitDeadlineTests.Without_a_free_lane_a_reached_expiry_waits_until_the_instant_before_which_no_delete_is_due`,
    `RetentionConformance.A_delete_behind_a_reviving_enqueue_costs_no_statement_until_its_commit_and_wake`
    and `RetentionConformance.An_item_that_falls_due_during_a_busy_workers_delete_pass_after_a_look_that_found_nothing_claimable_is_handed_on`.
12. **The report of a give-up.** At 10:09:00 the handler of `invoice-9` gives it up, and the
    give-up that worker 1 writes also writes the item's pending report, due at once (the
    transition `ReportDue`). So the lane that the attempt freed takes the report before it claims,
    and runs the handler's `HandleDeadAsync`. A take that took fewer than its free lanes spends
    only a report time it has reached; one that filled them, as this one does, leaves it, so that
    the next lane that an attempt frees takes again, also while claims keep the queue busy
    (`ReportsTaken`). Reports and items take turns on a lane while both are due, and neither waits
    for more than one call of the other per lane once the worker knows of the report. A claim also
    says whether a report is due, so a report due when the worker starts, or left by another
    worker, takes its turn on the first lane that an attempt frees after the worker's next claim
    or look; one that only a busy worker's claim found waits for a lane of that worker, or for
    another worker's look at its idle bound. Held by
    `WaitStateTests.A_due_report_makes_the_report_time_the_earlier_of_its_instant_and_the_one_the_look_found`,
    `WaitStateTests.A_take_spends_a_report_time_it_reached_and_no_later_one`,
    `WaitStateTests.A_take_that_filled_the_free_lanes_leaves_a_reached_report_time_for_the_next_lane_that_frees`,
    `WaitStateTests.A_lane_that_an_attempt_freed_takes_a_due_report_first_and_one_that_a_report_freed_gives_an_item_the_first_chance`,
    `WaitStateTests.A_claim_that_found_a_due_report_makes_a_lane_that_an_attempt_frees_take_first_and_one_that_a_report_frees_not`,
    `WaitStateTests.A_due_report_that_a_claim_found_and_the_worker_did_not_know_counts_also_at_the_instant_of_the_last_look`,
    `WaitStateTests.A_claim_that_found_a_due_report_keeps_a_reached_report_time_that_an_empty_take_made_count_as_none`,
    `DeadReportsConformance.On_one_lane_due_reports_and_claimable_items_take_turns`,
    `DeadReportsConformance.An_item_committed_while_failing_reports_hold_the_only_lane_runs_after_at_most_one_more_report_call`,
    `DeadReportsConformance.A_claim_says_whether_a_report_of_its_queue_was_due`,
    `DeadReportsConformance.A_report_due_when_the_worker_starts_takes_its_turn_after_the_first_item_while_claims_keep_the_one_lane_full`
    and `DeadReportsConformance.A_report_that_another_store_leaves_while_claims_keep_the_one_lane_full_takes_its_turn_after_the_next_item`.
13. **A report that fails is taken again.** At 10:09:05 the call of step 12 throws, and worker 1
    raises `Failed` with the item. The lane that the report freed looks before it takes, so that
    an item due then would go first (`TakesFirst`). A report that failed is due again a lease
    after its take, at 10:09:30 (the transition `ReportDue`), and the look finds the same: the
    deadline is 10:09:30 (*Report*), a deadline only while a lane is free. Then worker 1 takes the
    report again; the call succeeds, and the worker completes the report. A report that another worker's
    give-up or a crash left behind, the look finds, as it finds a claimable time (`Looked`). A take
    that finds nothing at once after a look that said a report was due, because a transaction
    locks the report, makes a reached report time count as none until the idle bound, as an empty
    claim does in step 7. Held by
    `WaitStateTests.After_a_report_that_failed_at_its_lease_end_its_lane_looks_and_a_due_item_goes_before_the_due_report`,
    `WaitStateTests.After_an_empty_take_behind_a_look_that_said_zero_a_freed_lane_takes_no_reached_report`,
    `WaitDeadlineTests.With_a_free_lane_the_worker_waits_until_a_report_time_that_is_its_idle_bound_away`,
    `WaitDeadlineTests.Without_a_free_lane_a_report_time_is_no_deadline`,
    `WaitDeadlineTests.After_an_empty_take_behind_a_look_that_said_zero_a_reached_report_time_counts_as_none`,
    `DeadReportsConformance.A_report_that_throws_is_taken_again_after_its_lease_until_a_call_succeeds_and_each_failure_raises_Failed_with_its_item`,
    `DeadReportsConformance.A_due_report_locked_by_an_open_transaction_costs_no_statement_until_the_idle_bound`
    and `DeadReportsConformance.A_lane_that_an_attempt_frees_while_a_locked_report_waits_for_the_idle_bound_looks_before_it_takes`.

The tests of the wait state are in `src/Moltaro.Work.Tests/Policy`; the conformance cases are
in `src/Moltaro.Work.TestSupport/Conformance` and run on each database.

## What an application can rely on

- **No statement while nothing is due.** An idle worker looks once per idle bound and sends
  nothing between; the few bounded exceptions are in
  [What waiting costs](../storage.md#what-waiting-costs).
- **New work starts within a wake-up.** A commit followed by `WakeAsync` starts a free lane at
  once. Without the wake, the item starts at the latest after an idle bound.
- **A due item starts at its due time.** A worker with a free lane claims it then; a worker
  without one hands it on to a worker that waits, also a due time that only its claim found or
  that only it knows, such as that of its own retry or defer, and a worker that stops hands on a
  due time that it knows; one that only a worker that crashed knew waits for another worker's
  idle bound.
- **A dead holder costs at most an idle bound after its lease.** A look finds the ended lease
  at once, and the next look comes at the latest an idle bound after the last.
- **Expired items are deleted in bounded batches,** at their expiry or at most an idle bound
  later, also by a worker whose lanes are busy.
- **A dead item is reported without polling.** A worker takes the report of its own give-up on the
  lane it freed, and a report that its look found at that time, or at most an idle bound later, once
  a lane is free; a report that failed is taken again once per lease. Reports and items share the
  lanes: while both are due they take turns on each lane, so neither waits for more than one call of
  the other per lane once the worker knows of the report; one that only a busy worker's claim found
  waits for a lane of that worker, or for another worker's look at its idle bound.
