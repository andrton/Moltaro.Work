namespace Moltaro.Work.Policy;

// What becomes of an attempt (rules 6 and 7 of concept section 3, the remarks of WorkWorker.RunAsync and of
// IWorkHandler): whether a claim is given up before its handler, what the worker writes after the handler, and the
// backoff of a retry. It decides from what it is given and depends on nothing of the library.
internal static class AttemptPolicy
{
    // After a claim: an attempt beyond the limit is given up without its handler, because the lease of the attempt
    // before it ended without an outcome.
    public static bool IsBeyondLimit(int attempt, int attemptLimit)
    {
        return attempt > attemptLimit;
    }

    // Whether the worker is releasing when it writes a claim after the handler (the remarks of WorkWorker.RunAsync):
    // once the stop began, also after the timeout; and after a heartbeat refused a claim of the attempt's batch before
    // the timeout, except for a claim whose own lease had ended, whose result counts. A single attempt is a batch of
    // one, whose refused claim is its own, so it is releasing at the stop alone.
    public static bool IsReleasing(bool stopping, bool refusedBeforeTimeout, bool leaseEnded)
    {
        throw new NotSupportedException("Releasing after a refusal in a batch is not implemented yet.");
    }

    // After the handler: Complete for Completed, also after the timeout or while releasing; Defer for Defer at any
    // attempt, the limit included, and also while releasing; Release for anything else while releasing; GiveUp for
    // GiveUp, and for Retry at the limit; Retry otherwise.
    public static AttemptWriteEnum GetWrite(AttemptEndEnum end, int attempt, int attemptLimit, bool releasing)
    {
        if (end == AttemptEndEnum.Completed)
        {
            return AttemptWriteEnum.Complete;
        }

        if (end == AttemptEndEnum.Defer)
        {
            return AttemptWriteEnum.Defer;
        }

        if (releasing)
        {
            return AttemptWriteEnum.Release;
        }

        if (end == AttemptEndEnum.GiveUp || attempt >= attemptLimit)
        {
            return AttemptWriteEnum.GiveUp;
        }

        return AttemptWriteEnum.Retry;
    }

    // Whether the outcome of an attempt is written in the handler's transaction: in a queue with HandleInTransaction,
    // after the handler returned a result, while no enqueue in that transaction failed. Otherwise the handler's
    // transaction, if there is one, is rolled back first and the outcome is written in a transaction of the store's own.
    // GetWrite is unchanged: for a result whose write succeeds, it decides which write, this decides where.
    public static bool WritesInHandlerTransaction(bool handleInTransaction, bool returnedResult, bool enqueueFailed)
    {
        return handleInTransaction && returnedResult && !enqueueFailed;
    }

    // The delay of a retry of attempt n: retryDelay doubled n - 1 times, at most maxRetryDelay, without overflow.
    public static TimeSpan GetRetryDelay(int attempt, TimeSpan retryDelay, TimeSpan maxRetryDelay)
    {
        long ticks = Math.Min(retryDelay.Ticks, maxRetryDelay.Ticks);

        // A doubling that would pass maxRetryDelay stops at it, so the ticks never overflow, and the loop ends once they
        // reach it, after at most 63 doublings whatever the attempt.
        for (int doubled = 1; doubled < attempt && ticks < maxRetryDelay.Ticks; doubled++)
        {
            ticks = ticks > maxRetryDelay.Ticks / 2 ? maxRetryDelay.Ticks : ticks * 2;
        }

        return TimeSpan.FromTicks(ticks);
    }
}
