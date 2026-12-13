using System.Diagnostics;
using Microsoft.Data.SqlClient.Diagnostics;

namespace Moltaro.Work.SqlServer.Tests.Database;

// Hands each command that Microsoft.Data.SqlClient reports before it sends it, a batch of several statements included,
// to an action: it observes the diagnostic listeners of the process and subscribes to each of SqlClient's as it appears,
// for that one event alone. SqlClient has several listeners of one name, one per kind of object that writes to it, so
// the one of its commands may appear after the others. SqlClient reports the begin and the commit of a transaction as
// events of their own, which are no commands. The action runs on the thread that sends the command, for every
// connection of the process.
internal sealed class SqlClientCommandObserver
    : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string ListenerName = "SqlClientDiagnosticListener";

    private readonly Action<Microsoft.Data.SqlClient.SqlConnection, bool> _command;

    // Guards _listenerSubscriptions, to which a listener's appearance adds while the run disposes them.
    private readonly Lock _lock = new();

    private readonly List<IDisposable> _listenerSubscriptions = [];

    private readonly IDisposable _listenersSubscription;

    public SqlClientCommandObserver(Action<Microsoft.Data.SqlClient.SqlConnection, bool> command)
    {
        _command = command;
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
            _listenerSubscriptions.Add(listener.Subscribe(this, name => name == SqlClientCommandBefore.Name || name == SqlClientTransactionCommitBefore.Name));
        }
    }

    public void OnNext(KeyValuePair<string, object?> diagnostic)
    {
        if (diagnostic.Value is SqlClientCommandBefore before && before.Command?.Connection is { } connection)
        {
            _command(connection, false);
        }
        else if (diagnostic.Value is SqlClientTransactionCommitBefore commit && commit.Connection is { } committing)
        {
            _command(committing, true);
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
