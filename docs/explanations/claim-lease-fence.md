# How an item is claimed, leased and fenced

An explanation for a developer who uses the library, not a specification. An animated version
of this page is
[claim-lease-fence.html](https://andrton.github.io/Moltaro.Work/explanations/claim-lease-fence.html).

Where to find the rest:
- **The rules:** rules 4, 5, 6, 9 and 10 of [concept §3, "Rules"](../concept.md#rules).
- **What each operation does to an item:** [the provider contract](../storage.md#the-provider-contract).

Every step below is held by a case of the conformance suite, which each provider passes on its
real database. The names of the cases are in folded blocks, after the steps they hold.

## The idea

> A claim makes an item held by one worker for a lease, and gives it a new fence. Every later
> write of that holder presents the fence. Once a lease has ended, the next claim takes the
> item with a new fence, and the old holder's writes are refused.

Nothing has to free an item whose holder died. Its lease ends by the database's clock, and the
next claim takes it.

A worker that lost its lease may still be running its handler, so the handler may run twice for
one item. The fence makes sure that only one of the two completes it.

## The parts

- **Claim.** A worker asks the store for many claimable items in one claim:
  - waiting items whose due time has come;
  - held items whose lease has ended, which go first.

  Each item it takes becomes held, and its fence and its attempts grow by one. Its lease ends a
  lease's length after the database's now. Two claims at once never take the same item.
- **Fence.** A number of the item that grows by one with every claim and is never reset. The
  claim hands it to the holder, and with the item's id it names that one claim.
- **Lease.** How long the item belongs to its holder. The holder keeps it with heartbeats
  while its handler runs. When it ends, the item is claimable again.
- **Fenced write.** A heartbeat, a completion, a retry, a give-up or a release. The worker also
  writes a handler's defer with one of them. A fenced write applies only to an item that is held
  with the fence that the write presents. Otherwise it writes nothing and reports the refusal.

  A give-up that makes the item dead also writes the item's pending report, in the same
  statement, with the fence of its claim. A worker of the queue takes the report and calls the
  handler's `HandleDeadAsync`, as [Reporting a dead item](../guide.md#reporting-a-dead-item) says.
  A refused give-up writes no report.
- **Scope row.** In a scoped queue, a claim also writes a row for the item's scope that names
  the held item. While that row exists, no other item of the scope is claimed.

Every time is the database's, so workers whose clocks disagree still agree on when a lease
ends.

## Step by step

The steps follow one coalescing queue and two workers, A and B, each with a store of its own.
The lease is 30 seconds. Steps 8 to 10 follow a scoped coalescing queue of imports, whose
two items belong to one scope, `customer-7`.

1. **An item waits.** A transaction enqueued `invoice-7` and committed. The item is waiting and
   due now, with fence 0 and no attempts.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `A_committed_item_is_claimable`

   </details>

2. **A claim takes it, with a new fence.** A and B claim at the same moment. A's claim takes the
   item, and B's claim does not get it.

   The item is held, and its fence and its attempts become 1. Its lease ends at 10:00:30 by the
   database's clock.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `Many_claimers_at_once_never_return_one_item_twice`
     - `Many_claimers_at_once_together_return_every_item`

   </details>

3. **A heartbeat moves the lease.** A's handler runs. At 10:00:10 A renews its lease with
   fence 1, and the lease now ends at 10:00:40.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `A_heartbeat_moves_the_lease`

   </details>

4. **The lease ends.** A's process stops answering, so no heartbeat comes. At 10:00:40 the lease
   ends by the database's clock, and the item is claimable again.

   The item is still marked held: nothing has to free it.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `The_next_claimable_time_is_never_a_lease_end_and_zero_once_a_lease_ended`

   </details>

5. **The claim again, with a new fence.** B claims and takes the item before any waiting item.
   The item is held by B with fence 2, attempt 2, and a lease that ends at 10:01:11.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `An_item_whose_lease_ended_is_claimed_again_as_its_next_attempt_with_a_new_fence`
     - `A_claim_takes_an_item_whose_lease_ended_before_a_waiting_item_that_was_due_earlier`

   </details>

6. **The old holder is refused.** A comes back, its handler done, and completes with fence 1.
   The item is held with fence 2, so the completion is refused and writes nothing.

   So is A's heartbeat. A retry, a give-up, a release or a defer would be refused too.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `The_heartbeat_and_the_completion_of_a_holder_whose_item_was_claimed_again_are_refused`
   - `RetriesConformance`
     - `A_retry_a_give_up_a_release_or_a_defer_with_a_reclaimed_fence_is_refused_and_writes_nothing`

   </details>

7. **The current holder completes.** B's handler ends, and B completes with fence 2. The write
   applies, and the coalescing item is deleted.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `Of_two_holders_of_one_item_only_the_current_one_completes_it`

   </details>

8. **A scope row holds the scope.** In the scoped queue, A's claim took `import-1` with fence 1
   and wrote the row of `customer-7`, which names `import-1`. `import-2` of the same scope is
   due, but B's claim does not take it while that row exists.

   B's claim would take items of other scopes.

   <details><summary>Tests</summary>

   - `ScopesConformance`
     - `No_item_is_claimed_while_another_item_of_its_scope_is_held`
     - `Concurrent_claimers_never_hold_two_items_of_one_scope_at_once`

   </details>

9. **The write that ends the hold frees the scope.** A completes `import-1` with fence 1: the
   item is deleted, and so is the row of `customer-7`. B's next claim takes `import-2`, with
   fence 1 and a row of `customer-7` that names it.

   <details><summary>Tests</summary>

   - `ScopesConformance`
     - `A_write_that_ends_a_hold_deletes_its_scope_row_and_the_next_item_of_the_scope_is_claimed`

   </details>

10. **A lease that ends keeps the scope.** B stops answering, and its lease ends. A's claim takes
    `import-2` again, with fence 2, and the row of `customer-7` still names it.

    So no other item of the scope is taken meanwhile. B's late completion, with fence 1, is
    refused and leaves A's row in place.

    <details><summary>Tests</summary>

    - `ScopesConformance`
      - `When_a_held_items_lease_ends_that_item_and_no_other_of_its_scope_is_claimed`
      - `A_write_with_a_reclaimed_fence_leaves_the_scope_row_of_the_current_holder`

    </details>

The cases are in `src/Moltaro.Work.TestSupport/Conformance`: `ClaimsConformance`,
`ScopesConformance` and `RetriesConformance`. They run in each provider's test project.

## What an application can rely on

- **One holder at a time.** Two claims never take the same item, and two items of one scope
  are never held at once.
- **A refused write changes nothing.** A holder whose lease was reclaimed cannot complete,
  retry, give up, release or defer the item. The store reports the refusal, and the worker
  reports it as `Refused`.
- **At least once.** A handler may run again for an item, after a lost lease or a stop, so a
  handler is written to be idempotent.

  Under the queue's option `HandleInTransaction`, the handler writes in a transaction that the
  worker begins for its attempt. Its writes in that transaction commit only together with the
  outcome of its attempt. The outcome's fenced write is the transaction's last statement. So a
  holder whose lease was reclaimed has it refused, and the worker rolls the handler's writes in
  that transaction back with it.
- **Every death is reported by its fence.** The report of a dead item carries the fence of the
  claim that died.
  - The next take drops a report whose item was requeued, revived or claimed again since. A call
    already running runs to its end.
  - A later death of the item is reported on its own.
  - An item that becomes dead at a claim beyond its attempt limit, after a lost lease, is
    reported too, without its handler having run.
- **A dead holder costs at most a lease and an idle bound.** Its item is claimed by the next
  claim of any worker after its lease ended. [How a worker wakes without polling](waking.md)
  says when that claim comes.
- **No lock of the library is held across a handler.** A claim and each write are short
  transactions of the store's own. Between them the item is protected by its lease and its fence
  alone.

  Under `HandleInTransaction`, the handler's transaction is open while the handler runs. It holds
  the locks of the handler's own writes and enqueues. The outcome's write in it comes after the
  handler returned, as its last statement. That write locks the item's row, unless an enqueue of
  the item's own key already did.
