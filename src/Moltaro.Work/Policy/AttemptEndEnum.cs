namespace Moltaro.Work.Policy;

// How the handler of an attempt ended, a failure counted as Retry. It is not WorkHandlerResultEnum, because the
// decision component uses nothing of the library.
internal enum AttemptEndEnum
{
    // The handler returned Completed.
    Completed = 1,

    // The handler asked for a retry, or failed: it threw or returned no result.
    Retry = 2,

    // The handler gave the item up.
    GiveUp = 3,

    // The handler deferred the item.
    Defer = 4,
}
