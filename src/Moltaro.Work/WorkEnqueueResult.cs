namespace Moltaro.Work;

/// <summary>
/// The outcome of an enqueue: what it did, and to which item.
/// </summary>
/// <param name="Status">
/// Whether an item was added, a coalescing item absorbed the enqueue, or a log or run item with the key is active.
/// </param>
/// <param name="ItemId">
/// The id of the added item, of the coalescing item that absorbed the enqueue, or of the active log or run item that
/// has the key: a number of at least 1, assigned by the database.
/// </param>
/// <remarks>
/// A <see langword="default"/> value has the status 0, which no enqueue returns.
/// </remarks>
public readonly record struct WorkEnqueueResult(WorkEnqueueStatusEnum Status, long ItemId)
{
    // A provider can report a waiting item's remaining delay in the enqueue response.
    // It may already be due when the transaction releases its lock. This hint is not part of the public value.
    internal TimeSpan? UntilDue { get; init; }

    /// <summary>Two results are equal when they have the same status and item id.</summary>
    public bool Equals(WorkEnqueueResult other) => Status == other.Status && ItemId == other.ItemId;

    /// <summary>Returns a hash code for the status and item id.</summary>
    public override int GetHashCode() => HashCode.Combine(Status, ItemId);
}
