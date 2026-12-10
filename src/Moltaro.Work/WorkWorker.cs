using System.Runtime.ExceptionServices;
using Moltaro.Signals;
using Moltaro.Work.Policy;

namespace Moltaro.Work;

/// <summary>
/// Runs the handler of one queue: claims due items, runs the handler for each on its lanes, or a batch handler for
/// each batch of them, keeps their leases and writes their outcomes, reports each dead item to the handler, and waits
/// for new work without polling.
/// </summary>
/// <remarks>
/// <para>
/// A worker is created over the application's <see cref="WorkClient"/>, whose store it uses, whose
/// <see cref="Moltaro.Signals.ISignals"/> wakes it and whose clock its own timers use. Several workers of one queue,
/// in one process or in many, share its items: a claim is exclusive, and every write of a holder is fenced, so that a
/// holder whose lease was reclaimed cannot complete the item.
/// </para>
/// <para>
/// A worker measures its claims, the outcomes it reports and what each of its looks finds through the instruments of
/// <see cref="WorkMetrics"/>, tagged with its queue's name.
/// </para>
/// <para>
/// Every member may be called from any thread at any time, except that <see cref="RunAsync"/> runs once.
/// </para>
/// </remarks>
public sealed class WorkWorker
{
    // 1 once RunAsync was called; changed only by Interlocked, so that two calls at once cannot both run.
    private int _runCalled;

    // The fields below are the state of the worker's loop, which only the loop reads and changes.

    // The worker's own stop: the caller's stoppingToken, or the first fault.
    private CancellationTokenSource? _stop;

    // The exception that ends the run, of the first raise in which a subscriber threw or of a wait for the signal that
    // failed, whichever came first. Once it is set, no event is raised.
    private ExceptionDispatchInfo? _fault;

    // What the deadline of the next wait depends on: the times the last look or claim found, the due time of a retry or
    // a defer since, and the delete's idle bound. Each step of the loop changes it by the transition named for that
    // step.
    private WaitState _wait;

    // Whether the last look came at the IdleBound deadline (rule 3): the claim at once after it, when it returned zero,
    // takes items that no signal brought, which idle_claims counts.
    private bool _lookAtIdleBound;

    // Whether the last claim reported more claimable work, so that a lane that frees claims.
    private bool _moreClaimable;

    // Whether a completion, a retry, a defer or a give-up of this worker ended an attempt since its last claim. What
    // such a write made claimable, such as the next item of a scope whose hold it ended, is taken by the claim that the
    // freed lane brings, at once or after a look; a stopping worker sends none, so it hands that on at its stop, as it
    // hands on a claimable time it knows, such as that of a delayed item whose wake reached only it. A look leaves the
    // flag, so that a stop during the look after a write still hands on; a hand-on for nothing costs another member a
    // claim and a look.
    private bool _endedSincePass;

    // No claim and no look before this time, after a claim, a look or a write failed.
    private DateTimeOffset? _passNotBefore;

    /// <summary>
    /// Creates a worker of a queue, with its options validated and copied. It starts nothing: <see cref="RunAsync"/>
    /// runs it.
    /// </summary>
    /// <param name="client">The client whose store and signals the worker uses.</param>
    /// <param name="queue">The queue whose items the worker handles.</param>
    /// <param name="handler">The handler run for each item.</param>
    /// <param name="options">
    /// The options of the worker; <see langword="null"/> means the defaults of <see cref="WorkWorkerOptions"/>. They
    /// are copied: a later change of the object has no effect on the worker.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="client"/>, <paramref name="queue"/> or <paramref name="handler"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An option is outside its range, with the name of the property as the
    /// <see cref="ArgumentException.ParamName"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <see cref="WorkWorkerOptions.HeartbeatInterval"/> is above half of <see cref="WorkWorkerOptions.LeaseDuration"/>,
    /// with the <see cref="ArgumentException.ParamName"/> <c>HeartbeatInterval</c>; or
    /// <see cref="WorkWorkerOptions.BatchSize"/> is from 2 to 1000, because this handler runs one item per call, with
    /// the <see cref="ArgumentException.ParamName"/> <c>BatchSize</c>.
    /// </exception>
    public WorkWorker(WorkClient client, WorkQueue queue, IWorkHandler handler, WorkWorkerOptions? options = null)
        : this(client, queue, handler, batchHandler: null, options)
    {
    }

    /// <summary>
    /// Creates a worker of a queue over a batch handler, which gets up to <see cref="WorkWorkerOptions.BatchSize"/>
    /// claimed items in one call, with its options validated and copied. It starts nothing: <see cref="RunAsync"/>
    /// runs it.
    /// </summary>
    /// <param name="client">The client whose store and signals the worker uses.</param>
    /// <param name="queue">The queue whose items the worker handles.</param>
    /// <param name="handler">The handler run for each batch of items.</param>
    /// <param name="options">
    /// The options of the worker; <see langword="null"/> means the defaults of <see cref="WorkWorkerOptions"/>, whose
    /// <see cref="WorkWorkerOptions.BatchSize"/> of 1 gives the handler one item per call. They are copied: a later
    /// change of the object has no effect on the worker.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="client"/>, <paramref name="queue"/> or <paramref name="handler"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An option is outside its range, <see cref="WorkWorkerOptions.BatchSize"/> among them, with the name of the
    /// property as the <see cref="ArgumentException.ParamName"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <see cref="WorkWorkerOptions.HeartbeatInterval"/> is above half of <see cref="WorkWorkerOptions.LeaseDuration"/>,
    /// with the <see cref="ArgumentException.ParamName"/> <c>HeartbeatInterval</c>;
    /// <see cref="WorkWorkerOptions.Lanes"/> times <see cref="WorkWorkerOptions.BatchSize"/> is above 1000, with the
    /// <see cref="ArgumentException.ParamName"/> <c>BatchSize</c>; or the <see cref="WorkQueue.HandleInTransaction"/> of
    /// <paramref name="queue"/> is on, with the <see cref="ArgumentException.ParamName"/> <c>queue</c>, because a batch
    /// is never handled in a transaction of the handler's.
    /// </exception>
    public WorkWorker(WorkClient client, WorkQueue queue, IWorkBatchHandler handler, WorkWorkerOptions? options = null)
        : this(client, queue, handler: null, batchHandler: handler, options)
    {
    }

    // The constructor of both: exactly one of handler and batchHandler is set by a caller that gave a handler.
    private WorkWorker(
        WorkClient client,
        WorkQueue queue,
        IWorkHandler? handler,
        IWorkBatchHandler? batchHandler,
        WorkWorkerOptions? options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(queue);

        if (handler is null && batchHandler is null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        if (batchHandler is not null && queue.HandleInTransaction)
        {
            throw new ArgumentException(
                "A batch handler is never run in a transaction of the handler's: the queue's HandleInTransaction is on.",
                nameof(queue));
        }

        options ??= new WorkWorkerOptions();

        int lanes = options.Lanes;
        int batchSize = options.BatchSize;
        TimeSpan leaseDuration = options.LeaseDuration;
        TimeSpan heartbeatInterval = options.HeartbeatInterval;
        TimeSpan attemptTimeout = options.AttemptTimeout;
        TimeSpan idleBound = options.IdleBound;
        TimeSpan failureDelay = options.FailureDelay;
        int retentionBatchSize = options.RetentionBatchSize;

        WorkChecks.CheckRange(lanes, 1, 1000, nameof(WorkWorkerOptions.Lanes));
        WorkChecks.CheckRange(batchSize, 1, 1000, nameof(WorkWorkerOptions.BatchSize));
        WorkChecks.CheckTimeSpan(leaseDuration, WorkChecks.LongestTimer, nameof(WorkWorkerOptions.LeaseDuration));
        WorkChecks.CheckTimeSpan(heartbeatInterval, WorkChecks.LongestTimer, nameof(WorkWorkerOptions.HeartbeatInterval));
        WorkChecks.CheckTimeSpan(attemptTimeout, WorkChecks.LongestTimer, nameof(WorkWorkerOptions.AttemptTimeout));
        WorkChecks.CheckTimeSpan(idleBound, WorkChecks.LongestTimer, nameof(WorkWorkerOptions.IdleBound));
        WorkChecks.CheckTimeSpan(failureDelay, WorkChecks.LongestTimer, nameof(WorkWorkerOptions.FailureDelay));
        WorkChecks.CheckRange(retentionBatchSize, 1, 100000, nameof(WorkWorkerOptions.RetentionBatchSize));

        // Both are at most the longest timer, so twice the interval cannot overflow; ticks compare without rounding.
        if (heartbeatInterval.Ticks * 2 > leaseDuration.Ticks)
        {
            throw new ArgumentException(
                "The heartbeat interval is at most half of the lease duration.",
                nameof(WorkWorkerOptions.HeartbeatInterval));
        }

        if (handler is not null && batchSize > 1)
        {
            throw new ArgumentException(
                "A handler of one item at a time takes a batch size of 1; a batch handler takes more.",
                nameof(WorkWorkerOptions.BatchSize));
        }

        // A claim and a heartbeat carry at most 1,000 claims, the bound of the provider contract.
        if (lanes * batchSize > 1000)
        {
            throw new ArgumentException(
                "The lanes times the batch size are at most 1000, the most items one claim asks for.",
                nameof(WorkWorkerOptions.BatchSize));
        }

        Client = client;
        Handler = handler;
        BatchHandler = batchHandler;
        Lanes = lanes;
        BatchSize = batchSize;
        LeaseDuration = leaseDuration;
        HeartbeatInterval = heartbeatInterval;
        AttemptTimeout = attemptTimeout;
        IdleBound = idleBound;
        FailureDelay = failureDelay;
        RetentionBatchSize = retentionBatchSize;
        Queue = queue;
    }

    /// <summary>
    /// The queue whose items the worker handles.
    /// </summary>
    public WorkQueue Queue { get; }

    // The client whose store, signals and clock the worker, its lanes and its attempts use.
    internal WorkClient Client { get; }

    // The handler run for each item, of a worker created over one; null for a worker over a batch handler.
    internal IWorkHandler? Handler { get; }

    // The handler run for each batch, of a worker created over one; null for a worker over a handler of one item.
    internal IWorkBatchHandler? BatchHandler { get; }

    // The validated options, copied by the constructor, as WorkWorkerOptions describes each.
    internal int Lanes { get; }

    internal int BatchSize { get; }

    internal TimeSpan LeaseDuration { get; }

    internal TimeSpan HeartbeatInterval { get; }

    internal TimeSpan AttemptTimeout { get; }

    internal TimeSpan IdleBound { get; }

    internal TimeSpan FailureDelay { get; }

    internal int RetentionBatchSize { get; }

    /// <summary>
    /// Raised once for every statement of the worker that failed, with no item: a check of the database, a claim, a
    /// take of reports, a look or a delete of expired items, which the worker tries again after
    /// <see cref="WorkWorkerOptions.FailureDelay"/>; a heartbeat, which it tries again after
    /// <see cref="WorkWorkerOptions.FailureDelay"/> or <see cref="WorkWorkerOptions.HeartbeatInterval"/>, whichever is
    /// shorter; a write of an outcome, or of the outcomes of a batch, in a transaction of the store's own, or a commit
    /// of the transaction of an attempt
    /// in a queue whose <see cref="WorkQueue.HandleInTransaction"/> is on, either of which leaves its item to its lease;
    /// a completion of a report, which leaves the report to its lease; or a set of the queue's key that hands the signal
    /// on, which is not tried again, because the idle bound covers it. Raised also once for every report of a dead item
    /// that failed, when the worker handles that failure before its stop began, with that item in
    /// <see cref="WorkWorkerFailedEventArgs.Item"/>: its <see cref="IWorkHandler.HandleDeadAsync"/>, or
    /// <see cref="IWorkBatchHandler.HandleDeadAsync"/>, threw or returned a <see langword="null"/> task, and the report
    /// is taken again after its lease; a failure that the worker handles once the stop began raises nothing. That raise
    /// does not delay the worker's passes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is raised on the worker's loop, never while the worker holds a lock, so a subscriber delays the worker while
    /// it runs, its heartbeats included: a slow subscriber can make the worker lose leases. The token of a handler
    /// whose lease ended is still cancelled at the lease's end, as the remarks of <see cref="RunAsync"/> say.
    /// </para>
    /// <para>
    /// Every subscriber is called on its own, in the order of subscription, also when an earlier one threw.
    /// </para>
    /// <para>
    /// A raise in which a subscriber threw is the last one, of this event and of <see cref="AttemptEnded"/>. The
    /// worker then stops as its stop does and raises neither event again, also not for a write that fails during that
    /// stop. <see cref="RunAsync"/> ends after the stop with that raise's exception, or, when more than one subscriber
    /// of that raise threw, with an <see cref="AggregateException"/> of that raise's exceptions. A wait for the signal
    /// that fails ends the raises in the same way: the raise before it is the last one.
    /// </para>
    /// </remarks>
    public event EventHandler<WorkWorkerFailedEventArgs>? Failed;

    /// <summary>
    /// Raised once for every attempt whose outcome the worker wrote, or whose write the fence refused, after that write,
    /// until a raise in which a subscriber threw, or a wait for the signal that failed; for a batch handler, once for
    /// each item of the batch, after the batch's one write.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is raised on the worker's loop, never while the worker holds a lock, so a subscriber delays the worker while
    /// it runs, its heartbeats included, as the remarks of <see cref="Failed"/> say. Its subscribers follow the rules of
    /// <see cref="Failed"/>: every subscriber is called on its own, in the order of subscription, also when an earlier
    /// one threw, and a raise in which a subscriber threw ends the run as the remarks of <see cref="Failed"/> say.
    /// </para>
    /// <para>
    /// In a queue whose <see cref="WorkQueue.HandleInTransaction"/> is on, it is raised after the commit of the attempt's
    /// transaction, or after its rollback when the fence refused the write. A write of the outcome in a transaction of
    /// the store's own that fails with a database error, and a commit of an attempt's transaction that fails, raise
    /// <see cref="Failed"/>, not this event: the item is left to its lease, and the next claim after its lease ended
    /// takes it again. A write in the attempt's transaction that fails is a failure of the attempt, written in a
    /// transaction of the store's own, as the remarks of <see cref="RunAsync"/> say.
    /// </para>
    /// </remarks>
    public event EventHandler<WorkAttemptEndedEventArgs>? AttemptEnded;

    /// <summary>
    /// Runs the worker until <paramref name="stoppingToken"/> is cancelled.
    /// </summary>
    /// <param name="stoppingToken">
    /// The stop of the worker. A token that is already cancelled gives a cancelled task, and nothing is done; once the
    /// worker runs, its cancellation stops the worker and the task completes.
    /// </param>
    /// <returns>A task that completes when the worker has stopped and every handler has ended.</returns>
    /// <remarks>
    /// <para>
    /// The worker first calls <see cref="IWorkStore.CheckDatabaseAsync"/>; an
    /// <see cref="InvalidOperationException"/> of it, a schema version or a database setting that does not fit, ends
    /// the run. It then joins its queue's signal, as a member of the group <c>moltaro.work</c> on the queue's key, and
    /// does one pass after every wait: it claims as many due items as it has free lanes, times
    /// <see cref="WorkWorkerOptions.BatchSize"/>, runs the handler for each item on a lane of its own, or a batch
    /// handler for each batch of up to <see cref="WorkWorkerOptions.BatchSize"/> of them, in the claim's order, on a lane
    /// of its own, renews their leases every <see cref="WorkWorkerOptions.HeartbeatInterval"/> for at most
    /// <see cref="WorkWorkerOptions.AttemptTimeout"/>, and writes each outcome with the claim's fence: a completion; a
    /// retry after the queue's backoff, for a failure or a <see cref="WorkHandlerResult.Retry"/>; giving up, at the
    /// queue's attempt limit or for a <see cref="WorkHandlerResult.GiveUp"/>; or a defer, at any attempt, for a
    /// <see cref="WorkHandlerResult.Defer"/>, which makes the item due again after its delay with the attempt given
    /// back. A claim beyond the attempt limit, which follows an attempt whose lease ended without an outcome, gives its
    /// item up without running the handler, with a reason that says so and no exception. After each write, or its
    /// refusal by the fence, it raises <see cref="AttemptEnded"/>. It deletes the queue's expired items in batches of
    /// <see cref="WorkWorkerOptions.RetentionBatchSize"/>, as a paragraph below says.
    /// </para>
    /// <para>
    /// A call of an <see cref="IWorkBatchHandler"/> is one attempt of each item of its batch. Its result for an item
    /// counts as a single handler's result counts, and each item's outcome is written on its own. A throw, a
    /// <see langword="null"/> list, a list of another length than the batch and a <see langword="null"/> element fail
    /// every item of the batch, each as a single attempt's failure: a retry after the backoff of its own attempt, or a
    /// give-up at the attempt limit, with an <see cref="InvalidOperationException"/> that says what was wrong for a
    /// result that does not fit. An item of the batch beyond the attempt limit is given up without the handler, also
    /// while the worker releases, and a batch with no other item calls no handler. The worker writes the outcomes of a
    /// batch in one command, <see cref="IWorkStore.WriteOutcomesAsync"/>, each with its claim's fence, so that a refused
    /// claim changes nothing and the others are written, and then raises <see cref="AttemptEnded"/> for each item, in
    /// the batch's order. A command that fails raises <see cref="Failed"/> once and leaves every item of the batch to
    /// its lease.
    /// </para>
    /// <para>
    /// Once an attempt has run for <see cref="WorkWorkerOptions.AttemptTimeout"/>, the worker cancels the handler's
    /// token and renews the leases of that attempt's items no more; that is all the timeout does, and for a batch
    /// handler it bounds the whole call. The handler's result then
    /// counts as usual: <see cref="WorkHandlerResult.Completed"/> completes the item while the fence still holds, a
    /// retry retries, a give-up gives up and a defer defers. A failure after the timeout, a throw or a
    /// <see langword="null"/> result alike, is recorded as the timeout:
    /// <see cref="WorkAttemptEndedEventArgs.Exception"/> is a <see cref="TimeoutException"/>, and the reason written is
    /// that exception's text, which names <c>AttemptTimeout</c>. After a stop began, the rule of the stop below
    /// applies, also after the timeout; a failure after the timeout is recorded as the timeout also when the stop
    /// releases the attempt, so the <see cref="WorkAttemptEndedEventArgs.Exception"/> of the release is then the
    /// <see cref="TimeoutException"/> as well.
    /// </para>
    /// <para>
    /// In a queue whose <see cref="WorkQueue.HandleInTransaction"/> is on, the worker begins a transaction for each
    /// attempt that runs the handler, through <see cref="IWorkStore.BeginTransactionAsync"/> with the handler's token,
    /// and gives it to the handler as <see cref="WorkItem.Transaction"/>. After a result it writes the outcome, the same
    /// write with the same arguments as without the option, as the transaction's last statement, without a token;
    /// commits the transaction, without a token; and then wakes the queues that the handler enqueued into through it:
    /// the handler's writes in it and the outcome commit together. A write that the fence refuses rolls the transaction
    /// back, with the handler's writes, and wakes no queue. Whatever fails before the commit, the begin, a throw or a
    /// <see langword="null"/> result of the handler, an enqueue in the transaction whose task failed, or the outcome's
    /// write, rolls the transaction back first; the worker then writes the attempt as a failure in a transaction of the
    /// store's own, with that exception: a retry, a give-up at the attempt limit, or a release after the stop began. A
    /// write of the outcome that throws is thus a counted failure. A commit that fails raises <see cref="Failed"/> and
    /// leaves the item to its lease: the worker cannot tell whether the commit happened, so it writes nothing more and
    /// wakes no queue. A claim beyond the attempt limit gives its item up in a transaction of the store's own and begins
    /// none.
    /// </para>
    /// <para>
    /// The token of a handler is cancelled when the stop begins, at the attempt's timeout, when the fence refuses a
    /// heartbeat of the attempt, and once <see cref="WorkWorkerOptions.LeaseDuration"/> has passed, by the client's
    /// clock, since the last renewal of the attempt's lease was sent; the token of a batch handler at the first of these
    /// for any item of its batch, each item's lease being its own. Each attempt watches each of its leases with a timer
    /// of its own, so a worker that a slow subscriber, a slow statement or a failing database holds up still cancels the
    /// token at the lease's end, when another worker may claim the item. The token is cancelled at the lease's end by the
    /// worker's clock, as a system timer fires: up to one tick of it early, or a few milliseconds late, when another
    /// worker may already hold the item. The fence, not the token, decides who may write: it refuses this holder's
    /// write once another claim took the item. Each heartbeat ends at the earliest end of a lease it renews; that end is
    /// no failure, and the next heartbeat goes at once, without the lease that ended. Otherwise the next one is due a
    /// heartbeat interval after the earliest renewal of the running attempts, or after the last heartbeat when that came
    /// later, and one that failed is tried again after <see cref="WorkWorkerOptions.FailureDelay"/> or
    /// <see cref="WorkWorkerOptions.HeartbeatInterval"/>, whichever is shorter.
    /// </para>
    /// <para>
    /// Between passes it waits for its queue's signal, or until the earliest time the database says something is
    /// claimable or expired, or a report of a dead item may be taken, bounded by <see cref="WorkWorkerOptions.IdleBound"/>;
    /// it sends no statement while it waits. While it has nothing to claim or delete and no report to take, it sends
    /// no statement but the heartbeats and the outcome writes of its attempts, the completions of its reports, the look
    /// at each idle bound and a few bounded cases, such as a wake for work that another worker took, a due or expired
    /// item or a due report that another transaction keeps locked, or a report that keeps failing, which costs a take
    /// and a look once per lease; <c>docs/storage.md</c> in the library's repository names each case and the statements
    /// it costs. No item that a claim would take waits beyond its wake-up or an idle bound while a worker has a free
    /// lane. The worker does not wait for lease ends, which heartbeats keep moving: an item whose holder died is
    /// claimed by the next claim of any worker after its lease ended, at the latest after an idle bound. A due item
    /// that another transaction keeps locked is claimed once that transaction ends and wakes a worker, by a commit and
    /// its <see cref="WorkTransaction.WakeAsync"/> or by another worker's write, or at the latest after an idle bound,
    /// which covers a rollback. Until then an item of another scope that falls due meanwhile, or of another key in a
    /// queue that is not scoped, waits as well; in a scoped queue the other items of the locked item's scope wait until
    /// that transaction ends. The idle bound counts from the worker's last look, and the heartbeats and the ends of
    /// attempts between looks do not move it.
    /// </para>
    /// <para>
    /// Because a set of a signal wakes one member of the group, a worker that knows of claimable work it does not take
    /// sets the queue's key itself: after a claim that filled its free lanes and found more claimable work, when a due
    /// time it knows of is reached while no lane is free, once for that time, after it released an item, or once after
    /// it released a batch, at its stop, and once at its stop when a completion, a retry, a defer or a give-up of its own ended an attempt since its last
    /// claim, or when it knows a time at which an item falls due, because a stopping worker claims nothing. While no
    /// lane is free it does not wait for its signal, which a set then hands to another member or leaves pending for its
    /// next wait. After any other write of its own that ends an attempt, it takes what that write made claimable on the
    /// lane the write freed, such as a completion of an item that an enqueue marked to run again, or the next item of a
    /// scope whose hold the write ended. After a retry or a defer, it waits at most its delay, unless another
    /// transaction keeps a due item locked, when it waits as the paragraph above says. Each claim also says how long
    /// until the queue's next waiting item falls due, so a worker whose claim fills its lanes knows that time without a
    /// look and hands it on at that time while no lane is free: that of a retry or a defer it wrote, of an item whose
    /// wake reached only it, or of one that another process wrote. A worker whose claims keep its lanes full still
    /// looks once its last look is an idle bound old, so that it deletes expired items and reports its gauges.
    /// </para>
    /// <para>
    /// At the earliest time the database says an item expires, a finished run after the queue's
    /// <see cref="WorkQueue.FinishedRetention"/> and a dead item after its <see cref="WorkQueue.DeadRetention"/>, or at
    /// most an idle bound later, the worker deletes up to <see cref="WorkWorkerOptions.RetentionBatchSize"/> expired items,
    /// the oldest first, with a lane free or none, and then looks. A backlog is deleted batch after batch, and the ends of
    /// attempts, the heartbeats and the claims of what each look finds come between the batches; a signal set during a
    /// pass stays pending until the pass has ended.
    /// </para>
    /// <para>
    /// For every item of its queue that becomes dead, given up by the handler, at the attempt limit or at a claim
    /// beyond it, the statement of the give-up wrote a pending report, unless it revived a coalescing item, and the
    /// worker calls <see cref="IWorkHandler.HandleDeadAsync"/>, or <see cref="IWorkBatchHandler.HandleDeadAsync"/>, for
    /// it, one report per call. It takes the queue's due reports, the earliest first, as many as it has free lanes: at the time its last look said the next report may be taken, within the
    /// idle bound, and on a lane that frees once a report is due. Reports and items share the lanes, and while both are
    /// due they take turns on each lane once the worker knows of the report, so that neither waits for more than one
    /// call of the other per lane: it knows of the report of its own give-up, of one its look found and of one that a
    /// claim of its own found due, so a report due when it starts or left by another worker takes its turn on the first
    /// lane that an attempt frees after its next claim or look. A lane that an attempt frees takes due reports first,
    /// such as that of a give-up of its own, and after a take that filled its free lanes the next lane that an attempt
    /// frees takes again. A lane that a report frees gives an item the first chance: it claims when the last claim
    /// found more, and otherwise looks first, and it takes only once that claim left a lane free or that look found
    /// nothing claimable. It takes none while no lane is free, and none after the stop began. Each report runs on a
    /// lane of its own, beside attempts and with no scope, under a lease of
    /// <see cref="WorkWorkerOptions.LeaseDuration"/> from the take, by the client's clock, which no heartbeat renews:
    /// the call's token is cancelled at the lease's end and when the stop begins. After a call that succeeded, also one
    /// that ended after its lease or the stop, the worker completes the report; a completion that is refused, because
    /// another taker completed the report or a later death of the item replaced it, is not reported. A call that failed
    /// raises <see cref="Failed"/> with the item, without a failure delay, and the report is taken again once its lease
    /// ended, by this worker or another. A report that another transaction keeps locked is taken at the idle bound,
    /// because no wake comes at that transaction's end, and a take drops the reports of items that a requeue, a revival
    /// or retention took out of the dead state before their report.
    /// </para>
    /// <para>
    /// When <paramref name="stoppingToken"/> is cancelled, the worker cancels the token of every running handler and
    /// every running report, and waits for each; a report whose call fails then stays pending. An attempt that ends
    /// after the stop began with <see cref="WorkHandlerResult.Defer"/> is written as a defer, as before the stop. One
    /// that ends with anything but <see cref="WorkHandlerResult.Completed"/> or <see cref="WorkHandlerResult.Defer"/> is
    /// released, also one whose <see cref="WorkWorkerOptions.AttemptTimeout"/> had passed: the item is waiting at once
    /// with the attempts it had before the claim, so a failure during a stop keeps neither its reason nor its backoff.
    /// Each outcome is written once; a write that fails leaves its item to its lease. The task completes once every
    /// handler has ended.
    /// </para>
    /// <para>
    /// A batch handler's attempt is released in the same way, item by item, when the stop began, and also when a
    /// heartbeat refused the claim of an item of the batch before the attempt's timeout: the call's token is cancelled,
    /// <see cref="WorkHandlerResult.Completed"/> completes, <see cref="WorkHandlerResult.Defer"/> defers, and every other
    /// item is released with its attempt given back, except, after a refusal, an item whose own lease had ended, whose
    /// result counts as the paragraph on batches says. A release after a refusal hands nothing on: the lane it freed
    /// claims or looks. Otherwise, after a lease of the batch ended or after the timeout, every result counts, as for a
    /// single attempt after its timeout, so the items of a call that throws then spend an attempt.
    /// </para>
    /// <para>
    /// A database error never ends the run: the statement that failed raises <see cref="Failed"/>, and the worker
    /// tries again after <see cref="WorkWorkerOptions.FailureDelay"/>. A wait for the signal that fails other than by
    /// the stop's cancellation ends the run with that exception, after the worker stopped, and raises neither event
    /// during that stop, because the worker could then wait for nothing. A subscriber of <see cref="Failed"/> or of
    /// <see cref="AttemptEnded"/> that throws ends the run after the stop, with the exception that the remarks of
    /// <see cref="Failed"/> name.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown by the call when <see cref="RunAsync"/> was called before. Reported by the task when
    /// <see cref="IWorkStore.CheckDatabaseAsync"/> refused the database.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Reported by the task when <paramref name="stoppingToken"/> was already cancelled when the method was called.
    /// </exception>
    /// <exception cref="AggregateException">
    /// Reported by the task when more than one subscriber of the last raise of <see cref="Failed"/> or of
    /// <see cref="AttemptEnded"/> threw; when one threw, the task reports that subscriber's exception, as the remarks of
    /// <see cref="Failed"/> say.
    /// </exception>
    public Task RunAsync(CancellationToken stoppingToken)
    {
        if (Interlocked.Exchange(ref _runCalled, 1) == 1)
        {
            throw new InvalidOperationException("RunAsync was called before: a worker runs once.");
        }

        if (stoppingToken.IsCancellationRequested)
        {
            return Task.FromCanceled(stoppingToken);
        }

        return RunLoopAsync(stoppingToken);
    }

    // The worker's loop: the check of the database, the passes until the stop, then the stop, which waits for every
    // attempt. The run ends with the fault, when one came.
    private async Task RunLoopAsync(CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _stop = stop;

        if (await CheckDatabaseAsync(stop.Token).ConfigureAwait(false))
        {
            var lanes = new WorkLanes(this, stop.Token);
            ISignalSubscription subscription = Client.Signals.Subscribe(Queue.SignalKey, WorkQueue.SignalGroup);

            try
            {
                await RunPassesAsync(subscription, lanes, stop.Token).ConfigureAwait(false);
            }
            finally
            {
                // Leaving at the stop hands a signal that the worker holds on to another member, which takes the work
                // this worker no longer claims.
                subscription.Dispose();
            }

            await EndLanesAsync(lanes).ConfigureAwait(false);

            // A stopping worker claims nothing, so it hands on, once, what its last writes made claimable and a time it
            // knows at which an item falls due.
            if (_endedSincePass || _wait.ClaimableAt is not null)
            {
                await HandOnAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        _fault?.Throw();
    }

    // The check of the database before anything else. Its InvalidOperationException ends the run; any other
    // failure is reported and tried again after FailureDelay. False when the stop or a fault came first.
    private async Task<bool> CheckDatabaseAsync(CancellationToken stopToken)
    {
        while (true)
        {
            try
            {
                await Client.Store.CheckDatabaseAsync(stopToken).ConfigureAwait(false);

                return true;
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception exception) when (exception is not InvalidOperationException)
            {
                RaiseFailed(exception);
            }

            try
            {
                await Task.Delay(FailureDelay, Client.TimeProvider, stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    // The passes until the stop (rules 11 and 13, the remarks of RunAsync and of the constructor of WorkClient): a take
    // of reports for the free lanes, which a look follows when it took fewer than it asked for, a claim for the free
    // lanes, which a look follows likewise, a delete of expired items, which a look always follows, or a look; between
    // them one wait, whose end decides the next pass, and the ends of attempts and reports and the heartbeats that come
    // meanwhile. A take goes before a claim, a claim before a delete, and a delete before a look, which the delete's own
    // look replaces.
    private async Task RunPassesAsync(ISignalSubscription subscription, WorkLanes lanes, CancellationToken stopToken)
    {
        bool take = false;
        bool claim = false;
        bool delete = false;
        bool look = false;

        // Whether the take to come is the one at once after a look that said zero for a report, at the Report deadline
        // that look gave, with nothing taken since.
        bool takeAfterZeroLook = false;

        // Whether the look to come follows such a take that took nothing.
        bool lookAfterEmptyTake = false;

        // Whether the claim to come is the one at once after a look that returned zero, at the Claimable deadline that
        // look gave, with nothing claimed since.
        bool claimAfterZeroLook = false;

        // Whether the look to come follows such a claim that took nothing.
        bool lookAfterEmptyClaim = false;

        // Whether the look to come is the one at the IdleBound deadline, until a claim or a delete takes its place.
        bool idleLook = false;

        _wait = new WaitState(Client.TimeProvider.GetUtcNow());

        while (!stopToken.IsCancellationRequested)
        {
            DateTimeOffset now = Client.TimeProvider.GetUtcNow();

            if ((take || claim || delete || look) && !(_passNotBefore > now))
            {
                _passNotBefore = null;

                try
                {
                    if (take)
                    {
                        (bool lookAfterTake, bool afterEmptyTake) = await TakeReportsAsync(lanes, takeAfterZeroLook, stopToken)
                            .ConfigureAwait(false);
                        take = false;

                        if (lookAfterTake)
                        {
                            look = true;
                            lookAfterEmptyTake = afterEmptyTake;
                        }
                    }
                    else if (claim)
                    {
                        (look, lookAfterEmptyClaim) = await ClaimAsync(lanes, claimAfterZeroLook, stopToken)
                            .ConfigureAwait(false);
                        claim = false;
                        idleLook = false;

                        // A claim that filled the lanes leaves no look, so none follows the take before it.
                        lookAfterEmptyTake &= look;
                    }
                    else if (delete)
                    {
                        await DeleteAsync(stopToken).ConfigureAwait(false);
                        delete = false;
                        look = false;
                        lookAfterEmptyClaim = false;
                        lookAfterEmptyTake = false;
                        idleLook = false;
                    }
                    else
                    {
                        await LookAsync(lookAfterEmptyClaim, lookAfterEmptyTake, idleLook, stopToken).ConfigureAwait(false);
                        look = false;
                        lookAfterEmptyClaim = false;
                        lookAfterEmptyTake = false;
                        idleLook = false;
                    }
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    // The same pass is tried again after the failure delay.
                    DelayPasses(exception);
                }

                continue;
            }

            // A pass that a failure delays has no deadline of the policy: the worker waits for the end of the delay, and
            // a signal meanwhile stays pending for its next wait. The idle bound counts from the last look, so that the
            // rounds that heartbeats end do not move it.
            bool laneFree = lanes.Free > 0;
            WaitDeadline? deadline = take || claim || delete || look ? null : _wait.GetDeadline(IdleBound, laneFree);

            // The worker waits for its signal, until the deadline, exactly while a lane is free; while none is, a
            // timer waits for the deadline, whatever its kind.
            using var round = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            Task<SignalWaitResultEnum>? signal = deadline is { } signalUntil && laneFree
                ? WaitForSignalAsync(subscription, signalUntil.At, round.Token)
                : null;
            Task? timer = deadline is { } timerAt && !laneFree ? DelayUntilAsync(timerAt.At, round.Token) : null;
            Task? delayed = _passNotBefore is { } notBefore ? DelayUntilAsync(notBefore, round.Token) : null;
            Task? heartbeat = lanes.NextHeartbeatAt is { } beatAt ? DelayUntilAsync(beatAt, round.Token) : null;
            Task? ended = lanes.Ended?.WaitAsync(round.Token);

            // The stop ends every round, because each has a wait linked to it: the delay while a pass is pending, and
            // otherwise the signal while a lane is free and an attempt's end while none is.
            await WaitForFirstAsync(round, signal, timer, delayed, ended, heartbeat).ConfigureAwait(false);

            if (ended is { IsCompletedSuccessfully: true })
            {
                bool freedByReport = lanes.ReportEnded;

                if (!await FreeLaneAsync(lanes).ConfigureAwait(false))
                {
                    _passNotBefore = Client.TimeProvider.GetUtcNow() + FailureDelay;
                }

                // A lane that an attempt freed takes a due report first, such as that of a give-up that ended the
                // attempt; one that a report freed gives an item the first chance, so that the two take turns.
                if (_wait.TakesFirst(Client.TimeProvider.GetUtcNow(), freedByReport))
                {
                    take = true;
                    takeAfterZeroLook = false;
                }

                // The freed lane claims when the last claim found more, and otherwise looks, which finds what the write
                // made claimable.
                if (_moreClaimable)
                {
                    claim = true;
                    claimAfterZeroLook = false;
                }
                else
                {
                    look = true;
                }
            }

            if (heartbeat is { IsCompletedSuccessfully: true } && lanes.Free < Lanes)
            {
                await HeartbeatAsync(lanes).ConfigureAwait(false);
            }

            if (signal is { IsFaulted: true })
            {
                Fault(signal.Exception.InnerException!);
            }
            else if (signal is { IsCompletedSuccessfully: true })
            {
                if (signal.Result == SignalWaitResultEnum.DeadlineReached)
                {
                    switch (deadline!.Value.Kind)
                    {
                        case WaitDeadlineEnum.Claimable:
                            claimAfterZeroLook = !claim && _wait.LookReturnedZero;
                            claim = true;
                            break;

                        case WaitDeadlineEnum.Report:
                            takeAfterZeroLook = !take && _wait.ReportAt <= _wait.LookedAt;
                            take = true;
                            break;

                        case WaitDeadlineEnum.Expired:
                            delete = true;
                            break;

                        default:
                            look = true;
                            idleLook = true;
                            break;
                    }
                }
                else
                {
                    claim = true;
                    claimAfterZeroLook = false;
                }
            }

            // A timer of more than the longest of TimeProvider ends early, before the deadline.
            if (timer is { IsCompletedSuccessfully: true } && Client.TimeProvider.GetUtcNow() >= deadline!.Value.At)
            {
                if (deadline.Value.Kind == WaitDeadlineEnum.Expired)
                {
                    delete = true;
                }
                else
                {
                    _wait = _wait.HandOnReached();

                    if (lanes.Free > 0)
                    {
                        // A lane freed meanwhile takes the item itself.
                        claim = true;
                        claimAfterZeroLook = false;
                    }
                    else
                    {
                        await HandOnAsync(stopToken).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    // Takes the queue's due reports for the free lanes, each leased for LeaseDuration, and starts each on a lane of its
    // own (rule 13). Returns whether a look follows: after a take that took fewer than it asked for, which may have
    // dropped stale reports while more are due. Returns too whether that look follows a take that took nothing at once
    // after a look that said zero, so that a report that another transaction locks is taken again at the idle bound.
    private async Task<(bool Look, bool AfterEmptyTake)> TakeReportsAsync(
        WorkLanes lanes,
        bool afterZeroLook,
        CancellationToken stopToken)
    {
        int count = lanes.Free;

        if (count == 0)
        {
            return (false, false);
        }

        DateTimeOffset sentAt = Client.TimeProvider.GetUtcNow();
        IReadOnlyList<WorkDeadReport> taken = await Client.Store.TakeReportsAsync(Queue, count, LeaseDuration, stopToken)
            .ConfigureAwait(false);
        DateTimeOffset takenAt = Client.TimeProvider.GetUtcNow();

        foreach (WorkDeadReport report in taken)
        {
            lanes.StartReport(report, sentAt, takenAt);
        }

        _wait = _wait.ReportsTaken(sentAt, filledLanes: taken.Count == count);

        if (taken.Count < count)
        {
            return (true, afterZeroLook && taken.Count == 0);
        }

        return (false, false);
    }

    // Claims BatchSize items for each free lane, measures the items it took, starts an attempt on a lane of its own for
    // each batch of them, at most BatchSize in the order of the claim, one claim each over a handler of one item, and
    // keeps the next due time and the due report that the claim found. Returns whether a look follows: after a claim
    // that took fewer than it asked for, and after one that filled the lanes once the last look is an idle bound old, so
    // that a worker whose claims keep finding more still deletes expired items and reports its gauges. A claim that
    // filled them and found more claimable work hands the signal on. Returns too whether that look follows a claim that
    // took nothing at once after a look that returned zero.
    private async Task<(bool Look, bool AfterEmptyClaim)> ClaimAsync(
        WorkLanes lanes,
        bool afterZeroLook,
        CancellationToken stopToken)
    {
        int count = lanes.Free * BatchSize;

        if (count == 0)
        {
            return (false, false);
        }

        DateTimeOffset sentAt = Client.TimeProvider.GetUtcNow();
        WorkClaimResult claimed = await Client.Store.ClaimAsync(Queue, count, LeaseDuration, stopToken).ConfigureAwait(false);
        _endedSincePass = false;

        if (claimed.Claims.Count > 0)
        {
            KeyValuePair<string, object?> tag = WorkMetrics.Tag(Queue);
            WorkMetrics.Claims.Add(claimed.Claims.Count, tag);

            // The claim at once after the look at the idle bound that returned zero takes items that no signal brought.
            if (afterZeroLook && _lookAtIdleBound)
            {
                WorkMetrics.IdleClaims.Add(claimed.Claims.Count, tag);
            }
        }

        foreach (WorkClaim[] batch in claimed.Claims.Chunk(BatchSize))
        {
            lanes.StartAttempt(batch, sentAt);
        }

        _moreClaimable = claimed.MoreClaimable;

        // The now after the answer: the database computed the next due time from its own now before it, so a deadline
        // is not earlier than the database's due time.
        _wait = _wait.Claimed(Client.TimeProvider.GetUtcNow(), claimed.UntilDue, claimed.ReportDue);

        if (claimed.Claims.Count < count)
        {
            return (true, afterZeroLook && claimed.Claims.Count == 0);
        }

        if (claimed.MoreClaimable)
        {
            await HandOnAsync(stopToken).ConfigureAwait(false);
        }

        return (_wait.IsLookIdleBoundOld(sentAt, IdleBound), false);
    }

    // Deletes up to RetentionBatchSize of the queue's expired items (rule 11), then looks. After a full batch the next one
    // comes at that look's Expired deadline, after a claim that is due at the same time; after a delete that took fewer,
    // the next comes no sooner than an idle bound after that look.
    private async Task DeleteAsync(CancellationToken stopToken)
    {
        int deleted = await Client.Store.DeleteExpiredAsync(Queue, RetentionBatchSize, stopToken).ConfigureAwait(false);

        await LookAsync(afterEmptyClaim: false, afterEmptyTake: false, atIdleBound: false, stopToken).ConfigureAwait(false);
        _wait = _wait.Deleted(tookFewer: deleted < RetentionBatchSize, IdleBound);
    }

    // Asks the database when the queue next has an item to claim, an item to delete and a report to take, and records the
    // gauges of what waits. afterEmptyClaim says whether the look follows a claim that took nothing at once after a look
    // that returned zero, afterEmptyTake whether it follows such a take of reports, and atIdleBound whether it comes at
    // the IdleBound deadline.
    private async Task LookAsync(bool afterEmptyClaim, bool afterEmptyTake, bool atIdleBound, CancellationToken stopToken)
    {
        WorkNextDue next = await Client.Store.GetNextDueAsync(Queue, stopToken).ConfigureAwait(false);

        // The now after the look: the database computed the durations from its own now before it, so a deadline is not
        // earlier than the database's time.
        DateTimeOffset now = Client.TimeProvider.GetUtcNow();

        _wait = _wait.Looked(
            now,
            next.UntilClaimable,
            next.UntilExpired,
            next.UntilReport,
            afterEmptyClaim,
            afterEmptyTake);
        _lookAtIdleBound = atIdleBound;

        KeyValuePair<string, object?> tag = WorkMetrics.Tag(Queue);
        WorkMetrics.Depth.Record(next.Depth, tag);
        WorkMetrics.OldestDueAge.Record(next.OldestDueAge?.TotalSeconds ?? 0, tag);
        WorkMetrics.DeadItems.Record(next.DeadItems, tag);
    }

    // Sets the queue's key, so that another member of the group takes claimable work this worker does not. A
    // failure is reported, and nothing more: a lost hand-on is covered by the idle bound.
    private async Task HandOnAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Client.Signals.SetAsync(Queue.SignalKey, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            RaiseFailed(exception);
        }
    }

    // Renews the leases of the running attempts. A heartbeat that failed is reported, and the lanes try it again as their
    // NextHeartbeatAt says. The stop does not cancel it: the leases are kept until every attempt has ended.
    private async Task HeartbeatAsync(WorkLanes lanes)
    {
        try
        {
            await lanes.HeartbeatAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RaiseFailed(exception);
        }
    }

    // The stop: the tokens of the handlers and of the reports are cancelled with it, and the worker waits for every attempt
    // and every report to end, renewing the leases of the attempts meanwhile, and reports each outcome, unless the raises
    // have ended. It takes no report. Its waits are not linked to the stop, which has come.
    private async Task EndLanesAsync(WorkLanes lanes)
    {
        while (lanes.Free < Lanes)
        {
            using var round = new CancellationTokenSource();
            Task? heartbeat = lanes.NextHeartbeatAt is { } beatAt ? DelayUntilAsync(beatAt, round.Token) : null;
            Task ended = lanes.Ended!.WaitAsync(round.Token);

            await WaitForFirstAsync(round, ended, heartbeat).ConfigureAwait(false);

            if (ended.IsCompletedSuccessfully)
            {
                await FreeLaneAsync(lanes).ConfigureAwait(false);
            }

            if (heartbeat is { IsCompletedSuccessfully: true } && lanes.Free < Lanes)
            {
                await HeartbeatAsync(lanes).ConfigureAwait(false);
            }
        }
    }

    // Takes the attempt or the report that ended out of the lanes and reports how it ended. False when a statement
    // failed: the write of the attempt's outcome or the commit of its transaction, or the completion of the report.
    private async Task<bool> FreeLaneAsync(WorkLanes lanes)
    {
        if (lanes.ReportEnded)
        {
            return EndReport(lanes);
        }

        return await EndAttemptAsync(lanes).ConfigureAwait(false);
    }

    // Takes the report that ended out of the lanes and reports how it ended (rule 13): a call that failed raises Failed
    // with the item, unless the stop had begun, and the report is due again at the end of its lease, by the client's
    // clock, without a failure delay; a completion that failed raises Failed without an item, a statement that failed;
    // a call that succeeded and was completed raises nothing. False when the completion failed.
    private bool EndReport(WorkLanes lanes)
    {
        (WorkReport report, Task<Exception?> run) = lanes.TakeEndedReport();

        if (run.IsFaulted)
        {
            RaiseFailed(run.Exception.InnerException!);

            return false;
        }

        if (run is { IsCompletedSuccessfully: true, Result: { } failure })
        {
            _wait = _wait.ReportDue(report.TakenAt + LeaseDuration);

            if (!_stop!.IsCancellationRequested)
            {
                Raise(Failed, new WorkWorkerFailedEventArgs(failure, report.Report.Item));
            }
        }

        return true;
    }

    // Takes the attempt that ended out of the lanes and reports how it ended for each of its claims: AttemptEnded after
    // its write, once per item, Failed once when the write, the outcome command of a batch or the commit of the
    // handler's transaction failed, which leaves the items to their leases, and nothing when the run was cancelled.
    // After a retry or a defer the claimable time it knows is at most its delay away, also when the freed lane claims
    // without a look; a completion, a retry, a defer or a give-up is remembered until the next claim, for the hand-on of
    // the stop. False when the write or the commit failed.
    private async Task<bool> EndAttemptAsync(WorkLanes lanes)
    {
        Task<IReadOnlyList<WorkAttemptEndedEventArgs>> ended = lanes.TakeEndedAttempt();

        if (ended.IsFaulted)
        {
            RaiseFailed(ended.Exception.InnerException!);

            return false;
        }

        if (!ended.IsCompletedSuccessfully)
        {
            return true;
        }

        bool released = false;

        foreach (WorkAttemptEndedEventArgs attempt in ended.Result)
        {
            EndAttempt(attempt);
            released |= attempt.Outcome == WorkAttemptOutcomeEnum.Released;
        }

        // After the raises, a release at the stop hands on, once for the attempt, the items that the stopping worker no
        // longer claims. A release after a refusal hands nothing on: the freed lane claims or looks instead. The stop has
        // cancelled the worker's own token, so the hand-on takes none.
        if (released && _stop!.IsCancellationRequested)
        {
            await HandOnAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return true;
    }

    // Measures the outcome of one item's attempt, keeps what it tells of the queue, and raises AttemptEnded.
    private void EndAttempt(WorkAttemptEndedEventArgs attempt)
    {
        KeyValuePair<string, object?> tag = WorkMetrics.Tag(Queue);

        // Before the raise: the measurement, so that a collector has it once the attempt was reported, and before both
        // the now of the write of a retry or a defer, so that neither a slow collector nor a slow subscriber moves its
        // deadline.
        switch (attempt.Outcome)
        {
            case WorkAttemptOutcomeEnum.Completed:
                WorkMetrics.Completions.Add(1, tag);
                _endedSincePass = true;
                break;

            case WorkAttemptOutcomeEnum.Retried:
                _wait = _wait.DueAgain(Client.TimeProvider.GetUtcNow() + attempt.Delay!.Value);
                WorkMetrics.Retries.Add(1, tag);
                _endedSincePass = true;
                break;

            // The give-up wrote the item's report, due at the database's now, unless it revived the item: the freed lane
            // takes it.
            case WorkAttemptOutcomeEnum.Dead:
                _wait = _wait.ReportDue(Client.TimeProvider.GetUtcNow());
                WorkMetrics.Dead.Add(1, tag);
                _endedSincePass = true;
                break;

            // As after a retry, and unlike after a release, nothing is handed on at once: the item is not claimable
            // before its delay; the freed lane claims what the end of its hold made claimable, a stop hands it on.
            case WorkAttemptOutcomeEnum.Deferred:
                _wait = _wait.DueAgain(Client.TimeProvider.GetUtcNow() + attempt.Delay!.Value);
                WorkMetrics.Deferrals.Add(1, tag);
                _endedSincePass = true;
                break;

            case WorkAttemptOutcomeEnum.Released:
            case WorkAttemptOutcomeEnum.Refused:
                break;
        }

        Raise(AttemptEnded, attempt);
    }

    // A failed claim or look: reported, and no claim or look is sent before FailureDelay has passed.
    private void DelayPasses(Exception exception)
    {
        RaiseFailed(exception);
        _passNotBefore = Client.TimeProvider.GetUtcNow() + FailureDelay;
    }

    private void RaiseFailed(Exception exception)
    {
        Raise(Failed, new WorkWorkerFailedEventArgs(exception));
    }

    // Calls every subscriber on its own, in the order of subscription, also when an earlier one threw; a raise in which
    // one threw is the last. Raised on the worker's loop, under no lock.
    private void Raise<TEventArgs>(EventHandler<TEventArgs>? subscribers, TEventArgs eventArgs)
    {
        if (_fault is not null)
        {
            return;
        }

        List<Exception>? thrown = null;

        foreach (EventHandler<TEventArgs> subscriber in Delegate.EnumerateInvocationList(subscribers))
        {
            try
            {
                subscriber(this, eventArgs);
            }
            catch (Exception exception)
            {
                (thrown ??= []).Add(exception);
            }
        }

        if (thrown is not null)
        {
            Fault(thrown.Count == 1 ? thrown[0] : new AggregateException(thrown));
        }
    }

    // Ends the raises and stops the worker with the first exception that ends its run.
    private void Fault(Exception exception)
    {
        if (_fault is not null)
        {
            return;
        }

        _fault = ExceptionDispatchInfo.Capture(exception);
        _ = _stop!.CancelAsync();
    }

    // A timer of the client's clock until at, as TimerDelay rounds it; one that ends early, at the longest timer of
    // TimeProvider, has the loop wait again.
    private Task DelayUntilAsync(DateTimeOffset at, CancellationToken cancellationToken)
    {
        return Task.Delay(TimerDelay.Until(at, Client.TimeProvider.GetUtcNow()), Client.TimeProvider, cancellationToken);
    }

    // The wait for the queue's signal, as a task that reports a failure of the call itself too, such as a subscription
    // whose signals were disposed.
    private static async Task<SignalWaitResultEnum> WaitForSignalAsync(
        ISignalSubscription subscription,
        DateTimeOffset until,
        CancellationToken cancellationToken)
    {
        return await subscription.WaitAsync(until, cancellationToken).ConfigureAwait(false);
    }

    // Waits until the first of the waits has completed, then ends the others through round and waits for them too, so
    // that no wait outlives its round and one that completed meanwhile is seen. The loop goes on on the thread pool,
    // never inside the call that completed a wait.
    private static async Task WaitForFirstAsync(CancellationTokenSource round, params Task?[] waits)
    {
        Task[] started = [.. waits.OfType<Task>()];

        await Task.WhenAny(started).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await round.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(started).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
