namespace Moltaro.Work;

/// <summary>
/// What a queue has next, as the database computed it from its own now: the durations a worker waits for.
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
/// <remarks>
/// Each value is a duration, not an instant, so that no two clocks are compared: the worker adds the shorter one,
/// bounded by its idle bound, to the now of its client's clock to find the deadline of its wait.
/// </remarks>
public readonly record struct WorkNextDue(TimeSpan? UntilClaimable, TimeSpan? UntilExpired);
