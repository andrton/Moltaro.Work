namespace Moltaro.Work;

/// <summary>
/// The policies of a queue, with their defaults.
/// </summary>
/// <remarks>
/// The constructor of <see cref="WorkQueue"/> validates the options and copies them: a later change of this object
/// has no effect on the queue. A number or a <see cref="TimeSpan"/> outside its range gives
/// <see cref="ArgumentOutOfRangeException"/>, and <see cref="MaxRetryDelay"/> below <see cref="RetryDelay"/> gives
/// <see cref="ArgumentException"/>; the <see cref="ArgumentException.ParamName"/> is the name of the property. A
/// <see cref="TimeSpan"/> option is greater than zero and at most 3650 days.
/// </remarks>
public sealed class WorkQueueOptions
{
    /// <summary>
    /// The most attempts of an item before it is dead. 1 to 1000; 10 by default.
    /// </summary>
    /// <remarks>
    /// An attempt is one claim, so a lease that ends without a completion counts as one.
    /// </remarks>
    public int AttemptLimit { get; set; } = 10;

    /// <summary>
    /// The delay after the first failed attempt; it doubles after each further one, up to <see cref="MaxRetryDelay"/>.
    /// Greater than zero and at most 3650 days; 10 seconds by default.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The longest delay before a retry. At least <see cref="RetryDelay"/> and at most 3650 days; 1 hour by default.
    /// </summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a finished run is kept, from the time it finished, before it is deleted. Greater than zero and at most
    /// 3650 days; 7 days by default.
    /// </summary>
    /// <remarks>
    /// Only a run is ever finished: a coalescing or log item is deleted after its success.
    /// </remarks>
    public TimeSpan FinishedRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a dead item is kept, from the time it was given up, before it is deleted. Greater than zero and at most
    /// 3650 days; 30 days by default.
    /// </summary>
    /// <remarks>
    /// Until then the application can read it with its reason and put it back by a requeue.
    /// </remarks>
    public TimeSpan DeadRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Whether the items of the queue may carry a scope, a second key of which at most one item is held at a time.
    /// <see langword="false"/> by default.
    /// </summary>
    public bool Scoped { get; set; }

    /// <summary>
    /// Whether the worker runs the handler in a transaction that it opens on the store's database for each attempt, and
    /// writes the attempt's outcome in it as its last statement before it commits: the handler's writes in it and the
    /// outcome commit together or not at all, and a holder whose lease was reclaimed has its write refused and the
    /// transaction rolled back. For short items whose work is writes to the store's database. <see langword="false"/> by
    /// default.
    /// </summary>
    /// <remarks>
    /// The handler gets the transaction as <see cref="WorkItem.Transaction"/>, whose remarks say what it may do with it.
    /// </remarks>
    public bool HandleInTransaction { get; set; }
}
