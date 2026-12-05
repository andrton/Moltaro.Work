namespace Moltaro.Work;

/// <summary>
/// A pending report of a dead item, as a provider took it: the item as its last attempt was claimed, the reason it was
/// given up with, and the fence of that claim.
/// </summary>
/// <remarks>
/// A provider creates it when <see cref="IWorkStore.TakeReportsAsync"/> takes the report; the worker passes its item
/// and reason to <see cref="IWorkHandler.HandleDeadAsync"/>, and presents the report to
/// <see cref="IWorkStore.CompleteReportAsync"/>. The item's id and the fence name one death of the item: an item that
/// is requeued or revived and dies again has a report with a later fence. It does not change after its constructor,
/// and every member may be called from any thread at any time.
/// </remarks>
public sealed class WorkDeadReport
{
    /// <summary>
    /// Creates a pending report of a dead item.
    /// </summary>
    /// <param name="item">The item as its last attempt was claimed.</param>
    /// <param name="reason">The reason the item was given up with.</param>
    /// <param name="fence">The fence of the claim of the item's last attempt; at least 1.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="item"/> or <paramref name="reason"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fence"/> is below 1.</exception>
    public WorkDeadReport(WorkItem item, string reason, long fence)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentOutOfRangeException.ThrowIfLessThan(fence, 1);

        Item = item;
        Reason = reason;
        Fence = fence;
    }

    /// <summary>
    /// The dead item as its last attempt was claimed: its <see cref="WorkItem.Attempt"/> is the number of that attempt.
    /// </summary>
    public WorkItem Item { get; }

    /// <summary>
    /// The reason the item was given up with, as the item keeps it.
    /// </summary>
    public string Reason { get; }

    /// <summary>
    /// The fence of the claim of the item's last attempt, which the completion of the report presents.
    /// </summary>
    public long Fence { get; }
}
