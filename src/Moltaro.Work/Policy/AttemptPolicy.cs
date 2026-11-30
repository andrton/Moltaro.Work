namespace Moltaro.Work.Policy;

// What becomes of an attempt (rules 6 and 7 of concept section 3, W9, W13): whether a claim is given up before its
// handler, what the worker writes after the handler, and the backoff of a retry. It decides from what it is given and
// depends on nothing of the library.
internal static class AttemptPolicy
{
    // After a claim: an attempt beyond the limit is given up without its handler, because the lease of the attempt
    // before it ended without an outcome.
    public static bool IsBeyondLimit(int attempt, int attemptLimit)
    {
        throw new NotSupportedException("The decision of an attempt is not implemented yet.");
    }

    // After the handler: Complete for Completed, also after the timeout or the stop; Release for anything else once the
    // stop began (W9); GiveUp for GiveUp, and for Retry at the limit; Retry otherwise.
    public static AttemptWriteEnum GetWrite(AttemptEndEnum end, int attempt, int attemptLimit, bool stopping)
    {
        throw new NotSupportedException("The decision of an attempt is not implemented yet.");
    }

    // The delay of a retry of attempt n: retryDelay doubled n - 1 times, at most maxRetryDelay, without overflow.
    public static TimeSpan GetRetryDelay(int attempt, TimeSpan retryDelay, TimeSpan maxRetryDelay)
    {
        throw new NotSupportedException("The decision of an attempt is not implemented yet.");
    }
}
