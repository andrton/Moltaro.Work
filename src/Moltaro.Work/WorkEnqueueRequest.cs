namespace Moltaro.Work;

/// <summary>
/// One request of a batch enqueue, <see cref="WorkTransaction.EnqueueAsync(IReadOnlyList{WorkEnqueueRequest}, CancellationToken)"/>:
/// the arguments of a single enqueue, <see cref="WorkTransaction.EnqueueAsync(WorkQueue, string?, string?, string?, TimeSpan?, CancellationToken)"/>.
/// </summary>
/// <param name="Queue">The queue of the item.</param>
/// <param name="Key">
/// The key of the item: required for a coalescing queue, optional for a log or run queue, with the rule of a single
/// enqueue's key.
/// </param>
/// <param name="Scope">The scope of the item, only in a queue that is <see cref="WorkQueue.Scoped"/>.</param>
/// <param name="Payload">
/// The data of a log or run item, required for one, <c>""</c> for an item without data; none for a coalescing item.
/// </param>
/// <param name="Delay">
/// How long after the database's now the item may first be claimed; <see langword="null"/> or zero means at once. Zero
/// to 3650 days.
/// </param>
/// <remarks>
/// A request checks nothing when it is created: the batch enqueue checks each request as the single enqueue checks its
/// arguments, before anything is written.
/// </remarks>
public sealed record WorkEnqueueRequest(
    WorkQueue Queue,
    string? Key = null,
    string? Scope = null,
    string? Payload = null,
    TimeSpan? Delay = null);
