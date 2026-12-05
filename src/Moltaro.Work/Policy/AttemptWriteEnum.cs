namespace Moltaro.Work.Policy;

// What the worker writes, with the claim's fence, once the handler of an attempt ended.
internal enum AttemptWriteEnum
{
    // The item is completed, as its shape says for a success.
    Complete = 1,

    // The item is due again after the backoff of its attempt.
    Retry = 2,

    // The item is dead with its reason.
    GiveUp = 3,

    // The item is waiting again at once, with the attempt given back, because the stop ended it.
    Release = 4,

    // The item is waiting again after the handler's delay, with the attempt given back, because the handler deferred
    // it.
    Defer = 5,
}
