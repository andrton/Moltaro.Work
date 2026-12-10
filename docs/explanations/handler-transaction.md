# How a handler's writes commit with its item

An explanation for a developer who uses the library, not a specification. An animated version
of this page is
[handler-transaction.html](https://andrton.github.io/Moltaro.Work/explanations/handler-transaction.html).

Where to find the rest:
- **The guarantee:** decision D3 of [concept §6](../concept.md#6-decisions).
- **How to use the option:** [the guide's "The handler's transaction"](../guide.md#the-handlers-transaction).
- **How a provider writes the outcome in it:**
  [a fenced write in a given transaction](../storage.md#a-fenced-write-in-a-given-transaction).

Every step below is held by a case of the conformance suite, which each provider passes on its
real database. The names of the cases are in folded blocks, after the steps they hold.

## The idea

> In a queue whose `HandleInTransaction` is on, the worker begins one transaction for an
> attempt, and the handler writes in it. The worker writes the attempt's outcome in it as its
> last statement and commits it. The handler's writes in that transaction commit only together
> with the outcome of its attempt.

The outcome's write is fenced, as every write of a holder is. So a holder whose lease was
reclaimed has it refused, and the worker rolls the handler's writes back with it.

At least once stays the guarantee. A handler may still run more than once for an item, so it
stays idempotent. Its effects outside the transaction, such as a mail it sends, may happen more
than once. It is never exactly once.

## The parts

- **The handler's transaction.** The worker begins it for each attempt that runs the handler, on
  a connection of the store's own, at READ COMMITTED. It gives it to the handler as
  `item.Transaction`. The handler writes in it and never ends it.
- **The outcome's write.** The completion, retry, give-up, defer or release that ends the
  attempt. It is the same fenced write as in a transaction of the store's own. It applies only to
  an item held with the claim's fence, as
  [How an item is claimed, leased and fenced](claim-lease-fence.md) explains. Here it is the
  transaction's last statement.
- **The commit.** The worker commits after a write that applied. After a write that the fence
  refused it rolls the transaction back.
- **A failure's write.** When anything fails before the commit, such as the handler throwing,
  the worker rolls the transaction back. It then writes the failure in a transaction of the
  store's own: a counted retry, or the item dead at its attempt limit.

## Step by step

The steps follow a coalescing queue and two workers, A and B. The queue's handler recomputes the
total of `customer-7` from the customer's orders, as the guide's example does. That total is a
row of the application's table `customer_total`. The lease is 30 seconds.

Step 1 is without the option, and steps 2 to 4 are with it.

1. **Two transactions, without the option.** The handler commits the total in a transaction of
   its own. A's process dies before A completes the item, so B claims the item and the work runs
   again.

   A claims `customer-7` with fence 1. The handler opens a connection and a transaction of its
   own: BEGIN, the UPDATE of the total to 120, COMMIT.

   A would then complete the item in a transaction of the store's own: BEGIN, the fenced DELETE
   with fence 1, COMMIT. But A's process dies between the two commits, before that BEGIN. The
   total is committed, and the item is still held.

   Its lease ends, and B claims it with fence 2. B's handler writes 120 once more, and B's
   completion deletes the item. This is the case of a worker that dies holding an item.

   <details><summary>Tests</summary>

   - `ClaimsConformance`
     - `An_item_whose_lease_ended_is_claimed_again_as_its_next_attempt_with_a_new_fence`

   </details>

2. **One transaction, with the option.** The handler's UPDATE and the worker's fenced DELETE are
   written in one transaction, which the worker begins and commits. Finishing the item costs one
   statement in that transaction.

   An order of `customer-7` changed, and the item waits again. A claims it with fence 1, and the
   worker begins the attempt's transaction: BEGIN, the handler's UPDATE of the total to 135, the
   worker's fenced DELETE with fence 1, COMMIT.

   Before the commit, another connection sees neither the new total nor the item gone. After it,
   it sees both.

   That finishing the item needs no second connection or transaction is counted by the
   measurement program, in [README's figures](../../README.md#the-handlers-transaction).

   <details><summary>Tests</summary>

   - `HandlerTransactionConformance`
     - `A_completion_commits_with_the_handlers_write_and_another_connection_sees_neither_before`
     - `With_the_option_the_outcome_costs_one_statement_in_the_handlers_transaction_and_the_rest_what_it_costs_without_it`

   </details>

3. **A stale holder.** A's lease ends while its transaction is open, and B claims the item. A's
   fenced DELETE is then refused, so A rolls its transaction back, its UPDATE with it. B's
   transaction commits.

   The item waits again. A claims it with fence 1 and begins its transaction. Then A's process
   pauses, or loses its network, so no heartbeat reaches the database. Its lease ends at
   10:10:30, and B claims the item with fence 2.

   A goes on: its UPDATE of the total to 150, then its fenced DELETE with fence 1. The DELETE
   finds no item held with that fence and deletes nothing.

   The write is refused, so A rolls its transaction back, its UPDATE with it. The attempt ends
   `Refused`. B's transaction, its UPDATE and its fenced DELETE with fence 2, commits.

   <details><summary>Tests</summary>

   - `HandlerTransactionConformance`
     - `A_result_of_a_holder_whose_lease_was_reclaimed_is_refused_and_rolled_back_with_the_handlers_write`
   - `ClaimsConformance`
     - `Of_two_holders_of_one_item_only_the_current_one_completes_it`

   </details>

4. **A handler that throws.** The handler writes in its transaction and then throws. The worker
   rolls the transaction back and writes the retry in a transaction of the store's own.

   The item waits again. A claims it with fence 1. In its transaction the handler updates the
   total to 160 and then throws.

   The worker rolls the transaction back, so the total stays 150. It writes the retry in a
   transaction of the store's own: BEGIN, the fenced UPDATE, COMMIT. That UPDATE makes the item
   wait for its backoff, with the handler's reason and the attempt counted.

   <details><summary>Tests</summary>

   - `HandlerTransactionConformance`
     - `A_handler_that_throws_or_returns_null_after_its_write_has_it_rolled_back_and_its_failure_counted`

   </details>

The cases are in `src/Moltaro.Work.TestSupport/Conformance`: `HandlerTransactionConformance` and
`ClaimsConformance`. They run in each provider's test project.

## What an application can rely on

- **The writes commit with the outcome.** The handler's writes in the transaction commit only
  together with the outcome of its attempt. That outcome is a completion, a retry, a give-up, a
  defer, or the release after a stop.
- **A stale holder commits none of them.** A holder whose lease was reclaimed has its outcome
  refused by the fence, and its writes in the transaction are rolled back.
- **A failure rolls them back and counts, except after a stop.** A throw, a `null` result or a
  failed write of the outcome rolls the transaction back. The attempt is then written as a
  failure in a transaction of the store's own. After a stop began, it is released instead, with
  its attempt given back. A commit that fails leaves the item to its lease.
- **At least once.** The handler may run again for an item, after a lost lease, a crash before
  the commit or a stop. Its writes commit again with each attempt that ends in a retry or a
  defer. So a handler is idempotent, as without the option, and its effects outside the
  transaction may happen more than once.
- **What it saves.** Finishing an item costs one statement in the handler's transaction, with no
  second connection and no transaction of the store's own.
  [README's figures](../../README.md#the-handlers-transaction) give the connections, begins,
  commits, statements and round trips per item with the option off and on, on each database.
- **While the handler keeps its rule.** It never ends the transaction itself, as
  [the guide](../guide.md#the-handlers-transaction) says. The guide also says when not to use the
  option: for long items, for effects outside the database, and for writes to another database.
