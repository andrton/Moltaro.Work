using System.Diagnostics;
using Microsoft.Data.SqlClient.Diagnostics;

namespace Moltaro.Work.SqlServer.Tests.Database;

// Hands each command that Microsoft.Data.SqlClient reports before it sends it, a batch of several statements included,
// to an action: it observes the diagnostic listeners of the process and subscribes to SqlClient's when it appears, for
// that one event alone. SqlClient reports the begin and the commit of a transaction as events of their own, which are
// no commands. The action runs on the thread that sends the command, for every connection of the process.
internal sealed class SqlClientCommandObserver
    : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string ListenerName = "SqlClientDiagnosticListener";

    private readonly Action<SqlClientCommandBefore> _command;

    // Guards _listenerSubscription, which a listener's appearance sets while the run disposes it.
    private readonly Lock _lock = new();

    private readonly IDisposable _listenersSubscription;

    private IDisposable? _listenerSubscription;

    public SqlClientCommandObserver(Action<SqlClientCommandBefore> command)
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
            _listenerSubscription ??= listener.Subscribe(this, name => name == SqlClientCommandBefore.Name);
        }
    }

    public void OnNext(KeyValuePair<string, object?> diagnostic)
    {
        if (diagnostic.Value is SqlClientCommandBefore before)
        {
            _command(before);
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
            _listenerSubscription?.Dispose();
        }
    }
}
