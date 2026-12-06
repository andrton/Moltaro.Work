using Moltaro.Signals;

namespace Moltaro.Work.Tests.Doubles;

// The ISignals of a signal host that hands each set of one key to step, as "wake" and the key, before it makes it, so
// that a test sees when the library woke that key among the steps of HandOutWorkStore. Everything else is the host's.
internal sealed class RecordingSignals(ISignals signals, string recordedKey, Action<string> step) : ISignals
{
    public SignalConnectionStateEnum State => signals.State;

    public event EventHandler<SignalConnectionChangedEventArgs>? StateChanged
    {
        add => signals.StateChanged += value;
        remove => signals.StateChanged -= value;
    }

    public ValueTask<SignalSetResult> SetAsync(string key, CancellationToken cancellationToken)
    {
        if (key == recordedKey)
        {
            step("wake " + key);
        }

        return signals.SetAsync(key, cancellationToken);
    }

    public ISignalSubscription Subscribe(string key, string group)
    {
        return signals.Subscribe(key, group);
    }
}
