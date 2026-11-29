namespace Moltaro.Work;

// The delay of a timer of the client's clock that is to fire at an instant, which the worker's loop and the lease timer
// of each attempt share. It is rounded up to whole milliseconds, because the timers of TimeProvider count whole
// milliseconds and would otherwise fire early; zero once the instant has come; and at most the longest timer of
// TimeProvider, beyond which the timer fires early and its owner, finding the instant not reached, waits again.
internal static class TimerDelay
{
    internal static TimeSpan Until(DateTimeOffset at, DateTimeOffset now)
    {
        long ticks = (at - now).Ticks;
        long milliseconds = ticks <= 0 ? 0 : (ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;

        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, (long)WorkChecks.LongestTimer.TotalMilliseconds));
    }
}
