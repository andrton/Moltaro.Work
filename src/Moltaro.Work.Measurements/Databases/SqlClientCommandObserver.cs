using System.Diagnostics;
using Microsoft.Data.SqlClient.Diagnostics;
using Moltaro.Work.Measurements.Counting;

namespace Moltaro.Work.Measurements.Databases;

// Counts each command that Microsoft.Data.SqlClient reports before it sends it, a batch of several statements included,
// for every connection of the process, from its creation to its dispose: it observes the diagnostic listeners of the
// process and subscribes to each of SqlClient's as it appears, for that one event alone. SqlClient has several
// listeners of one name, one per kind of object that writes to it, and reports the begin and the commit of a
// transaction as events of their own, which are no commands. A command is counted on the thread that sends it.
internal sealed class SqlClientCommandObserver
    : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string ListenerName = "SqlClientDiagnosticListener";

    private readonly Counter _commands;

    // Guards _listenerSubscriptions, to which a listener's appearance adds while the measurement disposes them.
    private readonly Lock _lock = new();

    private readonly List<IDisposable> _listenerSubscriptions = [];

    private readonly IDisposable _listenersSubscription;

    public SqlClientCommandObserver(Counter commands)
    {
        _commands = commands;
        _listenersSubscription = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name != ListenerName)
        {
            return;
        }

        lock (_lock)
        {
            _listenerSubscriptions.Add(listener.Subscribe(this, name => name == SqlClientCommandBefore.Name));
        }
    }

    public void OnNext(KeyValuePair<string, object?> diagnostic)
    {
        if (diagnostic.Value is SqlClientCommandBefore)
        {
            _commands.Add();
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        _listenersSubscription.Dispose();

        lock (_lock)
        {
            foreach (IDisposable subscription in _listenerSubscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
