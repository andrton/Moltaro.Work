using Moltaro.Signals;

namespace Moltaro.Work;

// A producer may have no worker in its process. Wake one through Signals at the earliest requested
// time. Its claim reads the next deadline, including later commits that shared this wake.
internal sealed class DelayedWakes(ISignals signals, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, ITimer Timer, long Version)> _pending = new(StringComparer.Ordinal);

    private long _version;

    internal long Version => Volatile.Read(ref _version);

    // False means the caller must send the signal now.
    internal bool Schedule(string key, DateTimeOffset at)
    {
        lock (_gate)
        {
            DateTimeOffset now = clock.GetUtcNow();
            TimeSpan remaining = at - now;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            // Every legal idle bound ends before such a delay. A worker will read the deadline itself.
            if (remaining > WorkChecks.LongestTimer)
            {
                return true;
            }

            long version = ++_version;
            if (_pending.TryGetValue(key, out var first) && first.At <= at)
            {
                _pending[key] = (first.At, first.Timer, version);
                return true;
            }

            // A timer must not keep the enqueuing request's execution context alive.
            using (ExecutionContext.SuppressFlow())
            {
                ITimer timer = clock.CreateTimer(_ => Fire(key, at), null, TimerDelay.Until(at, now), Timeout.InfiniteTimeSpan);
                _pending[key] = (at, timer, version);
            }

            first.Timer?.Dispose();
            return true;
        }
    }

    // A successful claim or look has learned the deadline. Keep the timer if another
    // transaction shared it after the read began, since the read may have missed that commit.
    internal void ReadCompleted(string key, long version)
    {
        if (version == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var pending) && pending.Version <= version)
            {
                _pending.Remove(key);
                pending.Timer.Dispose();
            }
        }
    }

    private void Fire(string key, DateTimeOffset at)
    {
        lock (_gate)
        {
            // A replaced timer may already have queued its callback.
            if (!_pending.TryGetValue(key, out var pending) || pending.At != at)
            {
                return;
            }

            TimeSpan remaining = TimerDelay.Until(at, clock.GetUtcNow());
            if (remaining > TimeSpan.Zero)
            {
                pending.Timer.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }

            _pending.Remove(key);
            pending.Timer.Dispose();
        }

        _ = SetAsync(key);
    }

    private async Task SetAsync(string key)
    {
        try
        {
            await signals.SetAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The producer has shut down. Workers recover a missed wake at their idle bound.
        }
    }
}
