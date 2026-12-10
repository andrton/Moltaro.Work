namespace Moltaro.Work;

/// <summary>
/// The options of a <see cref="WorkWorker"/>, with their defaults.
/// </summary>
/// <remarks>
/// The constructor of <see cref="WorkWorker"/> validates the options and copies them: a later change of this object
/// has no effect on the worker. A number or a <see cref="TimeSpan"/> outside its range gives
/// <see cref="ArgumentOutOfRangeException"/>; any other wrong value gives <see cref="ArgumentException"/>. The
/// <see cref="ArgumentException.ParamName"/> is the name of the property. A <see cref="TimeSpan"/> option is greater
/// than zero and at most <c>TimeSpan.FromMilliseconds(uint.MaxValue - 1)</c>, the longest timer of
/// <see cref="System.TimeProvider"/>. The timers of the worker run on the clock of its <see cref="WorkClient"/>.
/// </remarks>
public sealed class WorkWorkerOptions
{
    /// <summary>
    /// The number of calls of the handler that run at once, each on a lane of its own: attempts of an item, or of a
    /// batch of items for an <see cref="IWorkBatchHandler"/>, and reports of dead items. A claim asks for as many items
    /// as there are free lanes, times <see cref="BatchSize"/>, and a take for as many reports as there are free lanes.
    /// 1 to 1000; 1 by default.
    /// </summary>
    /// <remarks>
    /// <see cref="Lanes"/> times <see cref="BatchSize"/> is at most 1000, the most items one claim asks for and one
    /// heartbeat renews; above it gives <see cref="ArgumentException"/> with the
    /// <see cref="ArgumentException.ParamName"/> <c>BatchSize</c>.
    /// </remarks>
    public int Lanes { get; set; } = 1;

    /// <summary>
    /// The most items one call of an <see cref="IWorkBatchHandler"/> gets. 1 to 1000; 1 by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A worker on a batch handler claims up to its free lanes times <see cref="BatchSize"/> items, splits them in the
    /// claim's order into batches of at most <see cref="BatchSize"/>, the last one the shorter, and runs each batch as
    /// one call on one lane. It never waits to fill a batch: a call gets what was claimable, as the remarks of
    /// <see cref="IWorkBatchHandler"/> say.
    /// </para>
    /// <para>
    /// A worker on an <see cref="IWorkHandler"/> runs one item per call, so from 2 to 1000 its constructor gives
    /// <see cref="ArgumentException"/>; so does the constructor of either worker when <see cref="Lanes"/> times
    /// <see cref="BatchSize"/> is above 1000; both with the <see cref="ArgumentException.ParamName"/> <c>BatchSize</c>.
    /// Outside 1 to 1000 the constructor of either worker gives <see cref="ArgumentOutOfRangeException"/>.
    /// </para>
    /// </remarks>
    public int BatchSize { get; set; } = 1;

    /// <summary>
    /// The lease that each claim and each heartbeat sets, counted by the database's clock. Greater than zero and at
    /// most the longest timer of <see cref="System.TimeProvider"/>; 30 seconds by default.
    /// </summary>
    /// <remarks>
    /// An item whose lease ends without a completion may be claimed again by any worker, and that counts as an
    /// attempt. It is also the lease of each take of a report of a dead item, which no heartbeat renews: the call of
    /// <see cref="IWorkHandler.HandleDeadAsync"/>, or <see cref="IWorkBatchHandler.HandleDeadAsync"/>, has its token
    /// cancelled at that lease's end, and a report not completed by then may be taken again by any worker.
    /// </remarks>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often the worker renews the leases of the items it holds. Greater than zero and at most half of
    /// <see cref="LeaseDuration"/>; 10 seconds by default.
    /// </summary>
    /// <remarks>
    /// Above half of <see cref="LeaseDuration"/> it gives <see cref="ArgumentException"/>, so that one late heartbeat
    /// does not lose a lease.
    /// </remarks>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The longest one attempt of the handler runs before the worker cancels its token: one call, of an item or of a
    /// batch of items. Greater than zero and at most the longest timer of <see cref="System.TimeProvider"/>; 1 hour by
    /// default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// At the timeout the worker cancels the handler's token and renews the leases of that attempt's items no more; what
    /// then becomes of the attempt, the remarks of <see cref="WorkWorker.RunAsync"/> say. For a batch handler the
    /// timeout bounds the whole call, whatever the number of its items.
    /// </para>
    /// <para>
    /// A handler that does not end before the lease of its attempt ends loses the item to the next claim, which counts
    /// as an attempt, and the fence refuses its later write. It keeps its lane until it returns, so the lanes still
    /// bound the handlers that run at once.
    /// </para>
    /// </remarks>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// The longest the worker waits while nothing it knows is due. Greater than zero and at most the longest timer of
    /// <see cref="System.TimeProvider"/>; 1 minute by default.
    /// </summary>
    /// <remarks>
    /// The worker waits for its queue's signal or until the earliest due time it knows, whichever comes first. This
    /// bound alone limits how long an item waits when the process that committed it died before setting the signal.
    /// </remarks>
    public TimeSpan IdleBound { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long the worker waits after one of its own statements failed, before it tries again. Greater than zero and
    /// at most the longest timer of <see cref="System.TimeProvider"/>; 5 seconds by default.
    /// </summary>
    /// <remarks>
    /// A failure of the database, such as an unreachable server, never stops the worker: it is reported through
    /// <see cref="WorkWorker.Failed"/>, and the worker goes on after this delay. A failed heartbeat is tried again after
    /// this delay or after <see cref="HeartbeatInterval"/>, whichever is shorter, so that with an interval below half of
    /// the lease the try comes before the lease of a claim it renews ends.
    /// </remarks>
    public TimeSpan FailureDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The most items one delete of expired items removes. 1 to 100000; 1000 by default.
    /// </summary>
    public int RetentionBatchSize { get; set; } = 1000;
}
