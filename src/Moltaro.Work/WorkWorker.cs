namespace Moltaro.Work;

/// <summary>
/// Runs the handler of one queue: claims due items, runs the handler for each on its lanes, keeps their leases and
/// writes their outcomes, and waits for new work without polling.
/// </summary>
/// <remarks>
/// <para>
/// A worker is created over the application's <see cref="WorkClient"/>, whose store it uses, whose
/// <see cref="Moltaro.Signals.ISignals"/> wakes it and whose clock its own timers use. Several workers of one queue,
/// in one process or in many, share its items: a claim is exclusive, and every write of a holder is fenced, so that a
/// holder whose lease was reclaimed cannot complete the item.
/// </para>
/// <para>
/// Every member may be called from any thread at any time, except that <see cref="RunAsync"/> runs once.
/// </para>
/// </remarks>
public sealed class WorkWorker
{
    // 1 once RunAsync was called; changed only by Interlocked, so that two calls at once cannot both run.
    private int _runCalled;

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
    /// with the <see cref="ArgumentException.ParamName"/> <c>HeartbeatInterval</c>.
    /// </exception>
    public WorkWorker(WorkClient client, WorkQueue queue, IWorkHandler handler, WorkWorkerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(handler);

        options ??= new WorkWorkerOptions();

        int lanes = options.Lanes;
        TimeSpan leaseDuration = options.LeaseDuration;
        TimeSpan heartbeatInterval = options.HeartbeatInterval;
        TimeSpan attemptTimeout = options.AttemptTimeout;
        TimeSpan idleBound = options.IdleBound;
        TimeSpan failureDelay = options.FailureDelay;
        int retentionBatchSize = options.RetentionBatchSize;

        WorkChecks.CheckRange(lanes, 1, 1000, nameof(WorkWorkerOptions.Lanes));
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

        Client = client;
        Handler = handler;
        Lanes = lanes;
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

    // The handler run for each item.
    internal IWorkHandler Handler { get; }

    // The validated options, copied by the constructor, as WorkWorkerOptions describes each.
    internal int Lanes { get; }

    internal TimeSpan LeaseDuration { get; }

    internal TimeSpan HeartbeatInterval { get; }

    internal TimeSpan AttemptTimeout { get; }

    internal TimeSpan IdleBound { get; }

    internal TimeSpan FailureDelay { get; }

    internal int RetentionBatchSize { get; }

    /// <summary>
    /// Raised once for every statement of the worker that failed, before the worker waits
    /// <see cref="WorkWorkerOptions.FailureDelay"/> and tries again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is raised on the worker's loop, never while the worker holds a lock, so a subscriber delays the worker while
    /// it runs.
    /// </para>
    /// <para>
    /// Every subscriber is called on its own, in the order of subscription, also when an earlier one threw.
    /// </para>
    /// <para>
    /// A raise in which a subscriber threw is the last one, of this event and of <see cref="AttemptEnded"/>. The
    /// worker then stops as its stop does and raises neither event again, also not for a write that fails during that
    /// stop. <see cref="RunAsync"/> ends after the stop with that raise's exception, or, when more than one subscriber
    /// of that raise threw, with an <see cref="AggregateException"/> of that raise's exceptions.
    /// </para>
    /// </remarks>
#pragma warning disable CS0067 // Exception X2: nothing raises Failed or AttemptEnded until S7, which raises them and removes this pragma.
    public event EventHandler<WorkWorkerFailedEventArgs>? Failed;

    /// <summary>
    /// Raised once for every attempt whose outcome the worker wrote, or whose write the fence refused, after that write,
    /// until a raise in which a subscriber threw.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is raised on the worker's loop, never while the worker holds a lock, so a subscriber delays the worker while
    /// it runs. Its subscribers follow the rules of <see cref="Failed"/>: every subscriber is called on its own, in the
    /// order of subscription, also when an earlier one threw, and a raise in which a subscriber threw ends the run as
    /// the remarks of <see cref="Failed"/> say.
    /// </para>
    /// <para>
    /// A write of the outcome that fails with a database error raises <see cref="Failed"/>, not this event: the item is
    /// left to its lease, and the next claim after its lease ended takes it again.
    /// </para>
    /// </remarks>
    public event EventHandler<WorkAttemptEndedEventArgs>? AttemptEnded;
#pragma warning restore CS0067

    /// <summary>
    /// Runs the worker until <paramref name="stoppingToken"/> is cancelled. Not implemented yet.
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
    /// does one pass after every wait: it claims as many due items as it has free lanes, runs the handler for each on
    /// a lane of its own, renews their leases every <see cref="WorkWorkerOptions.HeartbeatInterval"/> for at most
    /// <see cref="WorkWorkerOptions.AttemptTimeout"/>, and writes each outcome with the claim's fence: a completion; a
    /// retry after the queue's backoff, for a failure or a <see cref="WorkHandlerResult.Retry"/>; or giving up, at the
    /// queue's attempt limit or for a <see cref="WorkHandlerResult.GiveUp"/>. After each write, or its refusal by the
    /// fence, it raises <see cref="AttemptEnded"/>. It deletes the queue's expired items in batches of
    /// <see cref="WorkWorkerOptions.RetentionBatchSize"/>.
    /// </para>
    /// <para>
    /// Once an attempt has run for <see cref="WorkWorkerOptions.AttemptTimeout"/>, the worker cancels the handler's
    /// token and renews the lease of that attempt no more; that is all the timeout does. The handler's result then
    /// counts as usual: <see cref="WorkHandlerResult.Completed"/> completes the item while the fence still holds, a
    /// retry retries and a give-up gives up. A failure after the timeout, a throw or a <see langword="null"/> result
    /// alike, is recorded as the timeout: <see cref="WorkAttemptEndedEventArgs.Exception"/> is a
    /// <see cref="TimeoutException"/>, and the reason written is that exception's text, which names
    /// <c>AttemptTimeout</c>. After a stop began, the rule of the stop below applies, also after the timeout; a
    /// failure after the timeout is recorded as the timeout also when the stop releases the attempt, so the
    /// <see cref="WorkAttemptEndedEventArgs.Exception"/> of the release is then the <see cref="TimeoutException"/> as
    /// well.
    /// </para>
    /// <para>
    /// Between passes it waits for its queue's signal, or until the earliest time the database says something is
    /// claimable or expired, bounded by <see cref="WorkWorkerOptions.IdleBound"/>; it sends no statement while it
    /// waits. It does not wait for lease ends, which heartbeats keep moving: an item whose holder died is claimed by
    /// the next claim of any worker after its lease ended, at the latest after an idle bound. A due item that a claim
    /// did not take because a transaction keeps it locked is waited for in the same way. Because a set of a signal
    /// wakes one member of the group, a worker that knows of claimable work it does not take sets the queue's key
    /// itself: after a claim that filled its free lanes, when a due time it knows of is reached while no lane is free,
    /// once for that time, and after a write of its own that makes an item waiting at once. After a write of its own
    /// that makes an item waiting later, its next deadline is at most that delay.
    /// </para>
    /// <para>
    /// When <paramref name="stoppingToken"/> is cancelled, the worker cancels the token of every running handler and
    /// waits for each. An attempt that ends after the stop began with anything but
    /// <see cref="WorkHandlerResult.Completed"/> is released, also one whose
    /// <see cref="WorkWorkerOptions.AttemptTimeout"/> had passed: the item is waiting at once with the attempts it had
    /// before the claim, so a failure during a stop keeps neither its reason nor its backoff. Each outcome is written
    /// once; a write that fails leaves its item to its lease. The task completes once every handler has ended.
    /// </para>
    /// <para>
    /// A database error never ends the run: the statement that failed raises <see cref="Failed"/>, and the worker
    /// tries again after <see cref="WorkWorkerOptions.FailureDelay"/>. A wait for the signal that fails other than by
    /// the stop's cancellation ends the run with that exception, after the worker stopped, because the worker could
    /// then wait for nothing. A subscriber of <see cref="Failed"/> or of <see cref="AttemptEnded"/> that throws ends
    /// the run after the stop, with the exception that the remarks of <see cref="Failed"/> name.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown by the call when <see cref="RunAsync"/> was called before. Reported by the task when
    /// <see cref="IWorkStore.CheckDatabaseAsync"/> refused the database.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// Thrown by the call after its checks: running a worker is not implemented yet.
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

        throw new NotSupportedException("Running a worker is not implemented yet.");
    }
}
