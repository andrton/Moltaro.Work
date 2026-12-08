using System.Diagnostics.CodeAnalysis;

namespace Moltaro.Work;

/// <summary>
/// What a queue has next, and what waits in it, as the database computed it from its own now: the durations a worker
/// waits for, and the values its gauges report.
/// </summary>
/// <param name="UntilClaimable">
/// The time until the queue's next item may be claimed: zero when one already may, an item whose lease has ended
/// included; <see langword="null"/> when no item is waiting and no lease has ended. It is never the time until a
/// lease ends. In a scoped queue it leaves out a waiting item whose scope is held, so that such an item does not hide
/// the later due times of the other scopes: the end of that hold makes it claimable.
/// </param>
/// <param name="UntilExpired">
/// The time until the queue's next finished run outlives its <see cref="WorkQueue.FinishedRetention"/>, or its next
/// dead item its <see cref="WorkQueue.DeadRetention"/>, whichever comes first: zero when one already has;
/// <see langword="null"/> when there is none.
/// </param>
/// <param name="UntilReport">
/// The time until the queue's next pending report of a dead item may be taken: zero when one is due;
/// <see langword="null"/> when none is pending. A report is due from the give-up that added it, and again once the
/// lease of its last take has ended.
/// </param>
/// <param name="Depth">
/// The number of the queue's waiting items, due or not. Held, finished and dead items do not count.
/// </param>
/// <param name="OldestDueAge">
/// The time since the due time of the queue's earliest waiting item that is due: how long the oldest due item has
/// waited, by the database's clock; <see langword="null"/> when no waiting item is due. It counts every waiting item,
/// one whose scope is held included, and no held item whose lease has ended.
/// </param>
/// <param name="DeadItems">The number of the queue's dead items, as <see cref="DeadItems"/> says.</param>
/// <remarks>
/// The times are durations, not instants, so that no two clocks are compared: the worker adds the shortest of
/// <paramref name="UntilClaimable"/>, <paramref name="UntilReport"/> and <paramref name="UntilExpired"/>, bounded by its
/// idle bound, to the now of its client's clock to find the deadline of its wait; <paramref name="UntilReport"/> only
/// while it has a free lane. <paramref name="Depth"/>, <paramref name="OldestDueAge"/> and
/// <paramref name="DeadItems"/> are what the gauges of <see cref="WorkMetrics"/> report.
/// </remarks>
[method: SetsRequiredMembers]
public readonly record struct WorkNextDue(
    TimeSpan? UntilClaimable,
    TimeSpan? UntilExpired,
    TimeSpan? UntilReport,
    long Depth,
    TimeSpan? OldestDueAge,
    long DeadItems)
{
    /// <summary>
    /// The most that <see cref="DeadItems"/> says: the count of the dead items is exact up to 10,000, and 10,001 means
    /// more than 10,000. A store counts at most this many of the queue's dead items, so that the cost of a look stops
    /// growing with them there.
    /// </summary>
    public const long MaxDeadItems = 10_001;

    /// <summary>
    /// The number of the queue's dead items: each one the queue keeps, however long ago it died, until a requeue, or an
    /// enqueue that revives a coalescing one, makes it wait again, or retention deletes it after its
    /// <see cref="WorkQueue.DeadRetention"/>. Waiting, held and finished items do not count. It is exact up to 10,000;
    /// 10,001, <see cref="MaxDeadItems"/>, means more than 10,000.
    /// </summary>
    /// <remarks>
    /// It is required, so that a store cannot report a queue that keeps dead items as having none by leaving it out: the
    /// constructor takes it, and an object initializer that does not set it does not compile.
    /// </remarks>
    public required long DeadItems { get; init; } = DeadItems;
}
