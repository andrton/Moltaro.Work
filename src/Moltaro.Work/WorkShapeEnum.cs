namespace Moltaro.Work;

/// <summary>
/// The shape of a queue: what one item stands for, what an enqueue does while an item of the same key waits or is
/// held, and what becomes of an item after its handler succeeded.
/// </summary>
/// <remarks>
/// The three shapes share one mechanism: claiming, leases, fences, retries, dead items and retention work the same
/// way in each. The value 0 is no shape, and <see cref="WorkQueue"/> refuses it.
/// </remarks>
public enum WorkShapeEnum
{
    /// <summary>
    /// One item per key, saying "this object needs attention". The key names the object, the item carries no payload,
    /// and the handler reads the object's current state.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A queue keeps one item per key in every state, so every enqueue names a key. "Now plus the delay" below is the
    /// database's now plus the delay of the enqueue.
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <b>While the item waits</b>, an enqueue adds nothing and reports <see cref="WorkEnqueueStatusEnum.Coalesced"/>.
    /// If the item's attempts are at zero, its due time becomes the earlier of its due time and now plus the delay; an
    /// item that waits for a retry keeps its due time, so that its backoff holds.
    /// </description></item>
    /// <item><description>
    /// <b>While the item is held</b>, an enqueue reports <see cref="WorkEnqueueStatusEnum.Coalesced"/> and marks the
    /// item to run once more, at the earliest now plus the delay that any such enqueue asked for. When the attempt
    /// ends, a completion makes the item waiting again at that time, with its attempts counted from zero; giving up
    /// does the same, as an enqueue of a dead item would; a retry or a release keeps the mark for the next attempt.
    /// So a handler that enqueues its own key with a delay makes its item run again after that delay.
    /// </description></item>
    /// <item><description>
    /// <b>While the item is dead</b>, an enqueue revives it and reports <see cref="WorkEnqueueStatusEnum.Added"/>: the
    /// item is waiting, due at now plus the delay, with its attempts counted from zero; its last reason stays until
    /// the next failure.
    /// </description></item>
    /// <item><description>
    /// <b>After success</b> the item is deleted.
    /// </description></item>
    /// </list>
    /// <para>
    /// The scope of the item is the one of the enqueue that added it; a later enqueue does not change it.
    /// </para>
    /// </remarks>
    Coalescing = 1,

    /// <summary>
    /// One item per enqueue: an event that has to be handled, with a payload that the application serializes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every enqueue gives a payload, <c>""</c> for an item without data. An enqueue without a key adds an item,
    /// whether another one waits or is held. After success the item is deleted; an application that wants the history
    /// declares a <see cref="Run"/> queue.
    /// </para>
    /// <para>
    /// A key is optional. While an item with that key is active, waiting or held, an enqueue of the same key adds
    /// nothing and reports <see cref="WorkEnqueueStatusEnum.KeyActive"/> with that item's id, and its payload is
    /// dropped. Once the item is deleted or dead, the key is free, and the same key adds a new item. So a key keeps
    /// out a second item only while the first is active; an event that has to be handled at most once, ever, needs
    /// the application's own unique row, written in the same transaction. A key cannot reschedule its own item either:
    /// while the item runs it still holds its key, so its handler's enqueue of that key reports
    /// <see cref="WorkEnqueueStatusEnum.KeyActive"/>.
    /// </para>
    /// </remarks>
    Log = 2,

    /// <summary>
    /// One item per enqueue, kept with its outcome so that an application can show its history.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every enqueue gives a payload that the application serializes, <c>""</c> for a run without data. An enqueue
    /// without a key adds an item. After success the item is kept as finished, with its attempts, its times and its
    /// last reason, for the queue's <see cref="WorkQueue.FinishedRetention"/>; a dead run is kept for its
    /// <see cref="WorkQueue.DeadRetention"/>.
    /// </para>
    /// <para>
    /// A key is optional. While a run with that key is active, waiting or held, an enqueue of the same key adds
    /// nothing and reports <see cref="WorkEnqueueStatusEnum.KeyActive"/> with that run's id, and its payload is
    /// dropped. A finished or dead run no longer holds its key, so the same key then adds a new run. So a key keeps
    /// out a second run only while the first is active; an operation that has to run at most once, ever, needs the
    /// application's own unique row, written in the same transaction. A key cannot reschedule its own run either:
    /// while the run is held it still holds its key, so its handler's enqueue of that key reports
    /// <see cref="WorkEnqueueStatusEnum.KeyActive"/>.
    /// </para>
    /// </remarks>
    Run = 3,
}
