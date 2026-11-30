using System.Diagnostics.Metrics;
using System.Runtime.ExceptionServices;
using Moltaro.Signals;
using Moltaro.Work.Policy;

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
    // failed, whichever came first (Q5). Once it is set, no event is raised.
    private ExceptionDispatchInfo? _fault;

    // The claimable time that the last look found, by the client's clock, or the due time of a retry that the worker
    // wrote since, when that is earlier. A claim sent at or after it, or the hand-on for it, spends it.
    private DateTimeOffset? _claimableAt;

    // Whether the last look returned zero, so that a claim at the Claimable deadline it gave comes at once after it;
    // false once a retry's due time is the claimable time.
    private bool _lookReturnedZero;

    // Whether the last look followed a claim that took nothing at once after a look that returned zero: a reached
    // claimable time then counts as none (W7).
    private bool _afterEmptyClaim;

    // The expiry that the last look found, by the client's clock: the now of that look plus its UntilExpired.
    private DateTimeOffset? _expiredAt;

    // No delete before this time, by the client's clock: an idle bound after the look that followed a delete that took
    // fewer than its batch; null after a full batch, which the next batch follows at its look's expiry (rule 11, W7).
    private DateTimeOffset? _deleteNotBefore;

    // Whether the worker handed on claimable work, and has since neither claimed nor looked and found nothing claimable
    // now: a look that finds work claimable now, while no lane is free, then hands on no more (W16). A claim and a quiet
    // look end it, so that an item that falls due after them is handed on once again.
    private bool _handedOn;

    // Whether the last look came at the IdleBound deadline (rule 3): the claim at once after it, when it returned zero,
    // takes items that no signal brought, which idle_claims counts.
    private bool _lookAtIdleBound;

    // Whether the last claim reported more claimable work, so that a lane that an attempt freed claims (W16).
    private bool _moreClaimable;

    // Whether a completion, a retry or a give-up of this worker ended an attempt since its last claim. What such a write
    // made claimable, such as the next item of a scope whose hold it ended, is taken by the claim that the freed lane
    // brings, at once or after a look; a stopping worker sends none, so it hands that on at its stop (W16). A look leaves
    // the flag, so that a stop during the look after a write still hands on; a hand-on for nothing costs another member
    // a claim and a look.
    private bool _endedSincePass;

    // No claim and no look before this time, after a claim, a look or a write failed (W12).
    private DateTimeOffset? _passNotBefore;

    // The now of the last look, by the client's clock, from which the idle bound counts (rule 3); the start of the passes
    // before the first look. A round that a heartbeat or an attempt's end ends does not move it.
    private DateTimeOffset _lookedAt;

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
    /// Raised once for every statement of the worker that failed: a check of the database, a claim, a look or a delete of
    /// expired items, which the worker tries again after <see cref="WorkWorkerOptions.FailureDelay"/>; a heartbeat, which
    /// it tries again after <see cref="WorkWorkerOptions.FailureDelay"/> or
    /// <see cref="WorkWorkerOptions.HeartbeatInterval"/>, whichever is shorter; a write of an outcome, which leaves its
    /// item to its lease; or a set of the queue's key that hands the signal on, which is not tried again, because the
    /// idle bound covers it.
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
    /// until a raise in which a subscriber threw, or a wait for the signal that failed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is raised on the worker's loop, never while the worker holds a lock, so a subscriber delays the worker while
    /// it runs, its heartbeats included, as the remarks of <see cref="Failed"/> say. Its subscribers follow the rules of
    /// <see cref="Failed"/>: every subscriber is called on its own, in the order of subscription, also when an earlier
    /// one threw, and a raise in which a subscriber threw ends the run as the remarks of <see cref="Failed"/> say.
    /// </para>
    /// <para>
    /// A write of the outcome that fails with a database error raises <see cref="Failed"/>, not this event: the item is
    /// left to its lease, and the next claim after its lease ended takes it again.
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
    /// does one pass after every wait: it claims as many due items as it has free lanes, runs the handler for each on
    /// a lane of its own, renews their leases every <see cref="WorkWorkerOptions.HeartbeatInterval"/> for at most
    /// <see cref="WorkWorkerOptions.AttemptTimeout"/>, and writes each outcome with the claim's fence: a completion; a
    /// retry after the queue's backoff, for a failure or a <see cref="WorkHandlerResult.Retry"/>; or giving up, at the
    /// queue's attempt limit or for a <see cref="WorkHandlerResult.GiveUp"/>. A claim beyond the attempt limit, which
    /// follows an attempt whose lease ended without an outcome, gives its item up without running the handler, with a
    /// reason that says so and no exception. After each write, or its refusal by the fence, it raises
    /// <see cref="AttemptEnded"/>. It deletes the queue's expired items in batches of
    /// <see cref="WorkWorkerOptions.RetentionBatchSize"/>, as a paragraph below says.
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
    /// The token of a handler is cancelled when the stop begins, at the attempt's timeout, when the fence refuses a
    /// heartbeat of the attempt, and once <see cref="WorkWorkerOptions.LeaseDuration"/> has passed, by the client's
    /// clock, since the last renewal of the attempt's lease was sent. Each attempt watches its lease with a timer of its
    /// own, so a worker that a slow subscriber, a slow statement or a failing database holds up still cancels the token
    /// at the lease's end, when another worker may claim the item. The token is cancelled at the lease's end by the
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
    /// claimable or expired, bounded by <see cref="WorkWorkerOptions.IdleBound"/>; it sends no statement while it
    /// waits. It does not wait for lease ends, which heartbeats keep moving: an item whose holder died is claimed by
    /// the next claim of any worker after its lease ended, at the latest after an idle bound. A claim that takes
    /// nothing is followed by a look. When that claim came at once after a look that said an item is claimable now,
    /// and the new look says so again, a transaction keeps that item locked, and its end wakes a worker: a commit and
    /// its <see cref="WorkTransaction.WakeAsync"/>, or another worker's write. The worker then waits for its signal or
    /// its idle bound, not for that time, and the idle bound covers a rollback. So, while a transaction keeps a due item
    /// locked, an item of another scope that falls due meanwhile, or of another key in a queue that is not scoped,
    /// waits until that transaction ends and wakes the workers, or until the idle bound; in a scoped queue the other
    /// items of the locked item's scope wait until that transaction ends. The idle bound counts from the worker's last
    /// look, and the heartbeats and the ends of attempts between looks do not move it.
    /// </para>
    /// <para>
    /// Because a set of a signal wakes one member of the group, a worker that knows of claimable work it does not take
    /// sets the queue's key itself: after a claim that filled its free lanes and found more claimable work, when a due
    /// time it knows of is reached while no lane is free, once for that time, after it released an item at its stop,
    /// and once at its stop when a completion, a retry or a give-up of its own ended an attempt since its last claim,
    /// because a stopping worker claims nothing. A look that finds work claimable now, while no lane is free, does not
    /// hand on again while every look since the worker's last hand-on has found work claimable now and it has claimed
    /// nothing since.
    /// After any other write of its own that ends an attempt, it takes what that write made claimable on the lane the
    /// write freed: it claims again when its last claim found more, and otherwise looks, which finds an item that the
    /// write made waiting at once, such as a completion of an item that an enqueue marked to run again, or the next item
    /// of a scope whose hold the write ended. After a retry, its next
    /// deadline is at most the retry's delay, unless a due row that another transaction locks makes the look return zero,
    /// when W7's rule applies. While no lane is free it does not wait for its signal, which a set then hands to another
    /// member or leaves pending for its next wait. A worker woken for nothing costs a claim and a look. So does, in a
    /// scoped queue, a due time that the worker learned before another item of that item's scope was claimed: at that
    /// time it claims and looks for nothing, or, holding that other item with no lane free, hands on once. A claim that
    /// fills its free lanes is followed by a look once the last look is an idle bound old, so that a worker whose claims
    /// keep finding more still deletes expired items and reports its gauges.
    /// </para>
    /// <para>
    /// At the earliest time the database says an item expires, a finished run after the queue's
    /// <see cref="WorkQueue.FinishedRetention"/> and a dead item after its <see cref="WorkQueue.DeadRetention"/>, or at
    /// most an idle bound later, the worker deletes up to <see cref="WorkWorkerOptions.RetentionBatchSize"/> expired items,
    /// the oldest first, with a lane free or none, and then looks. After a full batch the next one comes at that look's
    /// expiry, after a claim that is due at the same time, so that the ends of attempts, the heartbeats and the claims of
    /// what each look finds come between the batches; a signal set during a pass stays pending until the pass has ended.
    /// After a delete that took fewer than its batch, none included, the next delete comes no sooner than an idle bound
    /// after the look that followed it: the items left expire one at a time, or another transaction keeps them locked, a
    /// requeue or an enqueue that revives one, or another worker's delete. So an expired item that a transaction keeps
    /// locked costs one delete and one look per idle bound, and an expiry that comes meanwhile, of another item too, waits
    /// until then. While a transaction keeps a due item locked, each batch also costs a claim and a look; while no lane is
    /// free, the worker hands on once.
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

            await EndAttemptsAsync(lanes).ConfigureAwait(false);

            // A stopping worker claims nothing, so it hands on, once, what its last writes made claimable (W16).
            if (_endedSincePass)
            {
                await HandOnAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        _fault?.Throw();
    }

    // The check of the database before anything else (W12). Its InvalidOperationException ends the run; any other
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

    // The passes until the stop (W6, W7, W16, rule 11): a claim for the free lanes, which a look follows when it took
    // fewer than it asked for, a delete of expired items, which a look always follows, or a look; between them one wait,
    // whose end decides the next pass, and the ends of attempts and the heartbeats that come meanwhile. A claim goes
    // before a delete, and a delete before a look, which the delete's own look replaces.
    private async Task RunPassesAsync(ISignalSubscription subscription, WorkLanes lanes, CancellationToken stopToken)
    {
        bool claim = false;
        bool delete = false;
        bool look = false;

        // Whether the pass to come follows a look that returned zero, with nothing claimed since: the claim at once after
        // that look, and then the look after that claim when it took nothing (W7).
        bool afterZeroLook = false;

        // Whether the look to come is the one at the IdleBound deadline, until a claim or a delete takes its place.
        bool idleLook = false;

        _lookedAt = Client.TimeProvider.GetUtcNow();

        while (!stopToken.IsCancellationRequested)
        {
            DateTimeOffset now = Client.TimeProvider.GetUtcNow();

            if ((claim || delete || look) && !(_passNotBefore > now))
            {
                _passNotBefore = null;

                try
                {
                    if (claim)
                    {
                        (look, afterZeroLook) = await ClaimAsync(lanes, afterZeroLook, stopToken).ConfigureAwait(false);
                        claim = false;
                        idleLook = false;
                    }
                    else if (delete)
                    {
                        await DeleteAsync(stopToken).ConfigureAwait(false);
                        delete = false;
                        look = false;
                        afterZeroLook = false;
                        idleLook = false;
                    }
                    else
                    {
                        await LookAsync(afterZeroLook, idleLook, stopToken).ConfigureAwait(false);
                        look = false;
                        afterZeroLook = false;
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
            WaitDeadline? deadline = claim || delete || look
                ? null
                : WaitPolicy.GetDeadline(
                    _lookedAt,
                    _claimableAt,
                    _expiredAt,
                    IdleBound,
                    laneFree,
                    _afterEmptyClaim,
                    _deleteNotBefore);

            // The worker waits for its signal, until the deadline, exactly while a lane is free (W16); while none is, a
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
                if (!await EndAttemptAsync(lanes).ConfigureAwait(false))
                {
                    _passNotBefore = Client.TimeProvider.GetUtcNow() + FailureDelay;
                }

                // The freed lane takes what the write made claimable (W16).
                if (_moreClaimable)
                {
                    claim = true;
                    afterZeroLook = false;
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
                            afterZeroLook = !claim && _lookReturnedZero;
                            claim = true;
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
                    afterZeroLook = false;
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
                    // A time that the look found reached, while every look since the last hand-on found work claimable
                    // now and nothing was claimed, is not handed on again: once for that time (W16).
                    bool handedOn = _handedOn && _claimableAt <= _lookedAt;
                    _claimableAt = null;

                    if (lanes.Free > 0)
                    {
                        // A lane freed meanwhile takes the item itself.
                        claim = true;
                        afterZeroLook = false;
                    }
                    else if (!handedOn)
                    {
                        await HandOnAsync(stopToken).ConfigureAwait(false);
                        _handedOn = true;
                    }
                }
            }
        }
    }

    // Claims for the free lanes, measures the items it took, and starts an attempt of each claim. Returns whether a look
    // follows: after a claim that took fewer than it asked for, and after one that filled them once the last look is an
    // idle bound old, so that a worker whose claims keep finding more still deletes expired items and reports its gauges
    // (Q10). A claim that filled them and found more claimable work hands the signal on (W16). Returns too whether that
    // look follows a claim that took nothing at once after a look that returned zero (W7).
    private async Task<(bool Look, bool AfterEmptyClaim)> ClaimAsync(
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
        WorkClaimResult claimed = await Client.Store.ClaimAsync(Queue, count, LeaseDuration, stopToken).ConfigureAwait(false);
        _endedSincePass = false;
        _handedOn = false;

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

        foreach (WorkClaim claim in claimed.Claims)
        {
            lanes.Start(claim, sentAt);
        }

        _moreClaimable = claimed.MoreClaimable;

        // The claim took what was claimable when it was sent, and reported more when there was more.
        if (_claimableAt <= sentAt)
        {
            _claimableAt = null;
        }

        if (claimed.Claims.Count < count)
        {
            return (true, afterZeroLook && claimed.Claims.Count == 0);
        }

        if (claimed.MoreClaimable)
        {
            await HandOnAsync(stopToken).ConfigureAwait(false);
            _handedOn = true;
        }

        return (sentAt - _lookedAt >= IdleBound, false);
    }

    // Deletes up to RetentionBatchSize of the queue's expired items (rule 11), then looks. After a full batch the next one
    // comes at that look's Expired deadline, after a claim that is due at the same time; after a delete that took fewer,
    // the next comes no sooner than an idle bound after that look (W7).
    private async Task DeleteAsync(CancellationToken stopToken)
    {
        int deleted = await Client.Store.DeleteExpiredAsync(Queue, RetentionBatchSize, stopToken).ConfigureAwait(false);

        await LookAsync(afterEmptyClaim: false, atIdleBound: false, stopToken).ConfigureAwait(false);
        _deleteNotBefore = deleted < RetentionBatchSize ? _lookedAt + IdleBound : null;
    }

    // Asks the database when the queue next has an item to claim and an item to delete, and records the gauges of what
    // waits. afterEmptyClaim says whether the look follows a claim that took nothing at once after a look that returned
    // zero (W7), and atIdleBound whether it comes at the IdleBound deadline.
    private async Task LookAsync(bool afterEmptyClaim, bool atIdleBound, CancellationToken stopToken)
    {
        WorkNextDue next = await Client.Store.GetNextDueAsync(Queue, stopToken).ConfigureAwait(false);

        // The now after the look: the database computed the durations from its own now before it, so a deadline is not
        // earlier than the database's time (W6).
        DateTimeOffset now = Client.TimeProvider.GetUtcNow();

        _lookedAt = now;
        _claimableAt = next.UntilClaimable is { } untilClaimable ? now + untilClaimable : null;
        _expiredAt = next.UntilExpired is { } untilExpired ? now + untilExpired : null;
        _lookReturnedZero = next.UntilClaimable == TimeSpan.Zero;

        // A look that finds nothing claimable now ends the work that was handed on (W16).
        _handedOn &= _lookReturnedZero;
        _afterEmptyClaim = afterEmptyClaim;
        _lookAtIdleBound = atIdleBound;

        KeyValuePair<string, object?> tag = WorkMetrics.Tag(Queue);
        WorkMetrics.Depth.Record(next.Depth, tag);
        WorkMetrics.OldestDueAge.Record(next.OldestDueAge?.TotalSeconds ?? 0, tag);
    }

    // Sets the queue's key, so that another member of the group takes claimable work this worker does not (W16). A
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
    // NextHeartbeatAt says (W12). The stop does not cancel it: the leases are kept until every attempt has ended (W9).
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

    // The stop: the handlers' tokens are cancelled with it, and the worker waits for every attempt to end, renewing the
    // leases meanwhile, and reports each outcome, unless the raises have ended (W9). Its waits are not linked to the
    // stop, which has come.
    private async Task EndAttemptsAsync(WorkLanes lanes)
    {
        while (lanes.Free < Lanes)
        {
            using var round = new CancellationTokenSource();
            Task? heartbeat = lanes.NextHeartbeatAt is { } beatAt ? DelayUntilAsync(beatAt, round.Token) : null;
            Task ended = lanes.Ended!.WaitAsync(round.Token);

            await WaitForFirstAsync(round, ended, heartbeat).ConfigureAwait(false);

            if (ended.IsCompletedSuccessfully)
            {
                await EndAttemptAsync(lanes).ConfigureAwait(false);
            }

            if (heartbeat is { IsCompletedSuccessfully: true } && lanes.Free < Lanes)
            {
                await HeartbeatAsync(lanes).ConfigureAwait(false);
            }
        }
    }

    // Takes the attempt that ended out of the lanes and reports how it ended: AttemptEnded after its write, Failed when
    // the write failed, which leaves the item to its lease, and nothing when the run was cancelled. After a retry the
    // claimable time it knows is at most the retry's delay away, also when the freed lane claims without a look; after a
    // release it hands the signal on with no token, because the stop has cancelled its own (W16); a completion, a retry
    // or a give-up is remembered until the next claim, for the hand-on of the stop. False when the write failed.
    private async Task<bool> EndAttemptAsync(WorkLanes lanes)
    {
        Task<WorkAttemptEndedEventArgs> ended = lanes.TakeEnded();

        if (ended.IsFaulted)
        {
            RaiseFailed(ended.Exception.InnerException!);

            return false;
        }

        if (!ended.IsCompletedSuccessfully)
        {
            return true;
        }

        WorkAttemptEndedEventArgs attempt = ended.Result;

        // The now of the retry's write, read before the raise, so that a slow subscriber does not move its deadline.
        DateTimeOffset endedAt = Client.TimeProvider.GetUtcNow();

        // Measured before the raise, so that a collector has the measurement once the attempt was reported.
        Counter<long>? outcomes = attempt.Outcome switch
        {
            WorkAttemptOutcomeEnum.Completed => WorkMetrics.Completions,
            WorkAttemptOutcomeEnum.Retried => WorkMetrics.Retries,
            WorkAttemptOutcomeEnum.Dead => WorkMetrics.Dead,
            _ => null,
        };

        outcomes?.Add(1, WorkMetrics.Tag(Queue));
        Raise(AttemptEnded, attempt);

        if (attempt.Outcome is WorkAttemptOutcomeEnum.Completed or WorkAttemptOutcomeEnum.Retried or WorkAttemptOutcomeEnum.Dead)
        {
            _endedSincePass = true;
        }

        if (attempt.Outcome == WorkAttemptOutcomeEnum.Retried)
        {
            TimeSpan delay = AttemptPolicy.GetRetryDelay(attempt.Item.Attempt, Queue.RetryDelay, Queue.MaxRetryDelay);
            DateTimeOffset retryAt = endedAt + delay;

            // The retry's due time comes from no look, so a claim at it does not follow a look that returned zero (W7).
            if (!(_claimableAt <= retryAt))
            {
                _claimableAt = retryAt;
                _lookReturnedZero = false;
            }
        }
        else if (attempt.Outcome == WorkAttemptOutcomeEnum.Released)
        {
            await HandOnAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return true;
    }

    // A failed claim or look: reported, and no claim or look is sent before FailureDelay has passed (W12).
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

    // Ends the raises and stops the worker with the first exception that ends its run (Q5).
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
