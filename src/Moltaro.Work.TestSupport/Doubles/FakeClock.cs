using Microsoft.Extensions.Time.Testing;

namespace Moltaro.Work.TestSupport.Doubles;

// The fake clock of a test: a FakeTimeProvider, whose time moves only when the test advances it, that also watches every
// timer the code under test arms, changes or disposes. A test waits until the worker has armed the timer of its wait
// before it advances the time; advanced too early, the time would pass before the timer is armed, and the worker would
// wait for a later deadline. One clock serves the signal host and the clients over it, as W6 requires.
//
// Every timer that becomes due fires on the thread that advances the time before Advance returns, as long as no other
// thread reads the clock or changes a timer meanwhile; the tests advance only after an observed event, while the code
// under test waits.
public sealed class FakeClock : FakeTimeProvider
{
    // Guards _armed and _waits. FakeTimeProvider is never called under it.
    private readonly Lock _lock = new();

    // Every armed timer: when it is first due, and its period.
    private readonly Dictionary<ITimer, (DateTimeOffset DueAt, TimeSpan Period)> _armed = [];

    private readonly List<(DateTimeOffset From, DateTimeOffset To, int Count, TaskCompletionSource Armed)> _waits = [];

    // Completes once a timer of this clock is armed to fire at or before dueBy; at once if one already is.
    public Task WaitForTimerAsync(DateTimeOffset dueBy, CancellationToken cancellationToken)
    {
        return WaitForTimersAsync(DateTimeOffset.MinValue, dueBy, 1, cancellationToken);
    }

    // Completes once count timers of this clock are armed to fire at dueAt exactly; at once if they already are. A
    // worker's wait whose deadline is the now of the clock plus a duration of the test, such as its idle bound, arms
    // such a timer.
    public Task WaitForTimersAsync(int count, DateTimeOffset dueAt, CancellationToken cancellationToken)
    {
        return WaitForTimersAsync(dueAt, dueAt, count, cancellationToken);
    }

    // Whether a timer of this clock is armed to fire at or before dueBy now. A test that has waited for a timer checks
    // with it that none is armed to fire earlier.
    public bool IsTimerDueBy(DateTimeOffset dueBy)
    {
        DateTimeOffset now = GetUtcNow();

        lock (_lock)
        {
            return CountDue(DateTimeOffset.MinValue, dueBy, now) > 0;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeClockTimer(this, base.CreateTimer(callback, state, dueTime, period));

        Arm(timer, dueTime, period);

        return timer;
    }

    // Called after the timer of FakeTimeProvider was armed, so that a wait completes only once advancing fires it.
    internal void Arm(ITimer timer, TimeSpan dueTime, TimeSpan period)
    {
        DateTimeOffset now = GetUtcNow();

        lock (_lock)
        {
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                _armed.Remove(timer);
            }
            else
            {
                _armed[timer] = (now + dueTime, period);
            }

            for (int index = _waits.Count - 1; index >= 0; index--)
            {
                (DateTimeOffset from, DateTimeOffset to, int count, TaskCompletionSource armed) = _waits[index];

                if (CountDue(from, to, now) >= count)
                {
                    armed.SetResult();
                    _waits.RemoveAt(index);
                }
            }
        }
    }

    internal void Disarm(ITimer timer)
    {
        lock (_lock)
        {
            _armed.Remove(timer);
        }
    }

    private Task WaitForTimersAsync(DateTimeOffset from, DateTimeOffset to, int count, CancellationToken cancellationToken)
    {
        DateTimeOffset now = GetUtcNow();

        // Continuations run asynchronously, so that a test never advances the time inside the call that armed a timer.
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            if (CountDue(from, to, now) >= count)
            {
                return Task.CompletedTask;
            }

            _waits.Add((from, to, count, armed));
        }

        return armed.Task.WaitAsync(cancellationToken);
    }

    // The armed timers whose next due instant lies from "from" to "to", both included.
    private int CountDue(DateTimeOffset from, DateTimeOffset to, DateTimeOffset now)
    {
        int count = 0;

        foreach ((DateTimeOffset dueAt, TimeSpan period) in _armed.Values)
        {
            if (NextDue(dueAt, period, now) is { } next && next >= from && next <= to)
            {
                count++;
            }
        }

        return count;
    }

    // A timer whose due instant has come has fired, because FakeTimeProvider fires timers as the time passes them. A
    // one-shot timer is then due no more; a periodic one is due at the next multiple of its period.
    private static DateTimeOffset? NextDue(DateTimeOffset dueAt, TimeSpan period, DateTimeOffset now)
    {
        if (dueAt > now)
        {
            return dueAt;
        }

        if (period == TimeSpan.Zero || period == Timeout.InfiniteTimeSpan)
        {
            return null;
        }

        long periodsPassed = (now - dueAt).Ticks / period.Ticks;

        return dueAt + (period * (periodsPassed + 1));
    }
}
