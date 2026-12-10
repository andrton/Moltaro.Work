# The three shapes

An explanation for a developer who uses the library, not a specification. An animated version
of this page is [shapes.html](https://andrton.github.io/Moltaro.Work/explanations/shapes.html).

Where to find the rest:
- **The rules:** [concept §3, "Shapes"](../concept.md#shapes).
- **What an enqueue and a completion do to an item of each shape:**
  [the provider contract](../storage.md#the-provider-contract).

The three diagrams below move through the steps of their shapes. Every step is held by a case of
the conformance suite, which each provider passes on its real database. The names of the cases
are in folded blocks, after the steps they hold.

## The idea

> Every queue has one of three shapes. They share claims, leases, retries, dead items and
> retention, and differ in what an item means, what a second enqueue does, and what remains
> after success.

- **Coalescing:** one item per key, which names an object that needs attention. The item has
  no payload; its handler reads the object's current state.
- **Log:** one item per enqueue, an event to handle, with a payload.
- **Run:** one item per enqueue, like a log, kept with its outcome after success, so that an
  application can show its history.

A log item and a run may carry a key, which keeps a second item of that key out while one
waits or runs.

## Step by step

Each shape follows its diagram below.

### Coalescing: one item per key

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="../images/coalescing-dark.svg">
  <img alt="Coalescing with the key invoice-42: three enqueues while the item waits leave that one item, which runs; two enqueues during the run add one mark, so exactly one more run follows, and then the item is deleted." src="../images/coalescing-light.svg">
</picture>

1. **Three enqueues are one item.** Three enqueues of the key `invoice-42` while its item
   waits leave that one item.

   <details><summary>Tests</summary>

   - `EnqueueConformance`
     - `After_a_committed_enqueue_the_same_key_coalesces_into_its_item`

   </details>

2. **The item runs.** A worker claims the item, and its handler reads the invoice's current
   state.

   <details><summary>Tests</summary>

   - `WorkerConformance`
     - `A_commit_and_its_wake_start_the_handler_without_moving_a_clock`

   </details>

3. **Enqueues during the run add one mark.** Two enqueues while the handler runs mark the item
   to run once more.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `An_enqueue_while_the_item_is_held_makes_it_run_once_more_after_its_completion`

   </details>

4. **Exactly one more run.** The completion makes the item wait again, and one more run
   follows, on the latest state.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `An_enqueue_while_the_item_is_held_makes_it_run_once_more_after_its_completion`
   - `WorkerConformance`
     - `A_completion_that_applies_a_mark_starts_the_item_again_without_a_signal`

   </details>

5. **Then the item is deleted.** The enqueues during a run cost one more run, not one per
   enqueue.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `An_enqueue_while_the_item_is_held_makes_it_run_once_more_after_its_completion`

   </details>

### Log: one item per enqueue

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="../images/log-dark.svg">
  <img alt="Log: three enqueues, mail for order 17, webhook for order 18 and mail for order 19, become three items; each waits, runs and is deleted after its run." src="../images/log-light.svg">
</picture>

1. **An enqueue is an item.** The enqueue of the mail for order 17 adds an item, which waits.

   <details><summary>Tests</summary>

   - `ShapesConformance`
     - `Two_enqueues_without_a_key_are_two_items`

   </details>

2. **Every enqueue is an item of its own.** The enqueues of the webhook for order 18 and of the
   mail for order 19 add two more items.

   <details><summary>Tests</summary>

   - `ShapesConformance`
     - `Two_enqueues_without_a_key_are_two_items`

   </details>

3. **Each item runs.** A worker claims each item, and its handler gets the item's payload.

   <details><summary>Tests</summary>

   - `ShapesConformance`
     - `A_log_items_payload_reaches_its_handler`

   </details>

4. **Each item is deleted after its run.** A log keeps no history.

   <details><summary>Tests</summary>

   - `ShapesConformance`
     - `A_log_item_is_deleted_after_success`

   </details>

### Run: kept with its outcome

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="../images/run-dark.svg">
  <img alt="Run with the optional key nightly-import: an enqueue creates an item, which waits and then runs; a second enqueue with the same key while the item is active adds nothing; after success the item is kept with its outcome, completed, enqueued 10:00, finished 10:03, for the queue's finished retention." src="../images/run-light.svg">
</picture>

1. **An enqueue adds a run.** An enqueue with the key `nightly-import` adds an item, which
   waits.

   <details><summary>Tests</summary>

   - `EnqueueConformance`
     - `An_enqueue_of_a_log_or_run_key_that_an_active_item_has_reports_KeyActive_and_writes_nothing`

   </details>

2. **The run runs.** A claim takes the item as its first attempt, and the item keeps the time
   of its claim.

   <details><summary>Tests</summary>

   - `ShapesConformance`
     - `A_run_is_kept_finished_with_its_attempts_its_times_and_its_last_reason`

   </details>

3. **The same key adds nothing.** A second enqueue with the key while the item is active adds
   nothing and reports `KeyActive`.

   <details><summary>Tests</summary>

   - `EnqueueConformance`
     - `An_enqueue_of_a_log_or_run_key_that_an_active_item_has_reports_KeyActive_and_writes_nothing`

   </details>

4. **The run is kept.** After success the item is kept with its outcome, completed, enqueued
   10:00, finished 10:03, for the queue's finished retention.

   <details><summary>Tests</summary>

   - `ShapesConformance`
     - `A_run_is_kept_finished_with_its_attempts_its_times_and_its_last_reason`

   </details>

The cases are in `src/Moltaro.Work.TestSupport/Conformance` and run on each database.

## Each shape in detail

### Coalescing

- **An enqueue while the item waits** adds nothing, and the item's due time becomes the
  earlier of the two. The exception is an item with an attempt counted, which waits for a
  retry or was deferred after one. It keeps its due time: the rule looks at the attempts
  alone, so that a backoff holds.
- **An enqueue while the handler runs** marks the item to run once more after the current
  run, because the handler may have read the state before that change. Any number of
  changes during a run add one mark: one more run, not one per change, and none is lost.
- **After success** the item is deleted, unless it is marked to run once more. So the last
  run reads the latest state.
- **A dead item** is revived by the next enqueue, with its attempts counted from zero. After
  a fix, the next change of the object processes it again.

An enqueue without a delay is due at once, and a worker starts on it right away. To collect
a burst, the application names a delay, for example a second:

- every enqueue within that second finds the item waiting;
- the run starts once, a second after the first enqueue, on the latest state;
- the delay is counted from the database's now, on the database's clock.

### Log

Each item carries a payload that the application serializes. An enqueue always gives one:
`""` for an item without data.

- **After success** the item is deleted.
- **An optional key** keeps a second item out while the first is active. While an item with
  that key waits or runs, an enqueue with the same key adds nothing and reports `KeyActive`.
  Afterwards the key is free, and the same key adds a new item. So a business transaction
  that is retried while its first mail still waits adds no second mail.

### Run

- **After success** a run is kept, with its status, attempts, times and last reason, for the
  queue's finished retention.
- **An optional key** keeps two runs with that key from being active at once. With the key
  `nightly-import`, an enqueue of a second import adds nothing and reports `KeyActive` while
  one waits or runs. Once that run ends, the key is free again.

## What an application can rely on

- **A coalescing item runs on the latest state.** Any number of enqueues while it waits are
  one item, and any number during a run are one more run; none is lost.
- **A log item is handled once per enqueue,** at least once, and deleted after success.
- **A run is kept** with its status, attempts, times and last reason for the queue's finished
  retention. An application reads that history from the table, as
  [Reading the tables](../storage.md#reading-the-tables) shows.
- **A key of a log item or a run is free again** once its item finished or died. An item that
  must be handled at most once, ever, needs the application's own unique row, written in the
  same transaction.
