namespace Moltaro.Work;

/// <summary>
/// What an enqueue did. The value 0 is never returned, so a <see langword="default"/> result claims nothing.
/// </summary>
public enum WorkEnqueueStatusEnum
{
    /// <summary>
    /// An item became waiting that was neither waiting nor held before: a new item, or a dead coalescing item revived
    /// by the enqueue.
    /// </summary>
    Added = 1,

    /// <summary>
    /// A coalescing item of the same key, already waiting or held, absorbed the enqueue. Nothing new was added; what
    /// the enqueue changed in that item is said by <see cref="WorkShapeEnum.Coalescing"/>.
    /// </summary>
    Coalesced = 2,

    /// <summary>
    /// A log or run item with the same key is active: waiting or held. Nothing was written, and the payload of this
    /// enqueue was dropped. The result's <see cref="WorkEnqueueResult.ItemId"/> is the id of the active item. Once a
    /// log item is deleted or dead, or a run is finished or dead, its key is free again.
    /// </summary>
    KeyActive = 3,
}
