using Microsoft.Extensions.Logging;

namespace Moltaro.Work.TestSupport.Conformance;

// Driver diagnostics for the counted data source alone. Npgsql sends BEGIN with the first
// command. MySqlConnector sends both boundaries separately.
public sealed class TransactionLog(StatementCount statements, bool separateBegin) : ILoggerFactory, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;

    public bool IsEnabled(LogLevel logLevel) => true;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (eventId.Name == "CommittedTransaction" || (separateBegin && eventId.Name == "StartedTransaction"))
        {
            statements.AddTransactionRequests(1);
        }
    }
}
