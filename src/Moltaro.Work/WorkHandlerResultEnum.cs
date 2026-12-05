namespace Moltaro.Work;

/// <summary>
/// The kind of a <see cref="WorkHandlerResult"/>: what a handler asks for after the attempt it ran. A result never has
/// the value 0.
/// </summary>
public enum WorkHandlerResultEnum
{
    /// <summary>
    /// The work of the item is done, as <see cref="WorkHandlerResult.Completed"/> says.
    /// </summary>
    Completed = 1,

    /// <summary>
    /// Another attempt after the queue's backoff, as <see cref="WorkHandlerResult.Retry"/> says.
    /// </summary>
    Retry = 2,

    /// <summary>
    /// The item is dead at once, as <see cref="WorkHandlerResult.GiveUp"/> says.
    /// </summary>
    GiveUp = 3,

    /// <summary>
    /// The item is waiting again after a delay, the attempt given back, as <see cref="WorkHandlerResult.Defer"/> says.
    /// </summary>
    Defer = 4,
}
