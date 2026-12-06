using System.Data;
using System.Data.Common;

namespace Moltaro.Work.TestSupport.Doubles;

// A caller's transaction that touches no database: the transaction of the tests of the core and of the hosting
// package, the transaction of an attempt that HandOutWorkStore begins, and the transaction of another database that
// every provider's store refuses. It loses its connection when it ends, by a commit or a rollback, as the transactions
// of Microsoft.Data.SqlClient and MySqlConnector do; the core's check of an enqueue reads that. Not every driver does
// so: Npgsql keeps the connection, and may recycle the transaction object for a transaction of another connection, as
// Recycle does. Steps hears each commit and each dispose; CommitException has a commit end its transaction and then
// fail, as one whose result was lost; DisposeException has a dispose fail, as Microsoft.Data.SqlClient's rollback may
// once the server ended the session: it finds the parser broken while the connection still reads Open, as the State of
// FakeDbConnection does.
public sealed class FakeDbTransaction : DbTransaction
{
    private DbConnection? _connection;

    public FakeDbTransaction(DbConnection connection)
    {
        _connection = connection;
    }

    // Called with "commit" at each commit and with "dispose" at each dispose; null for a transaction whose steps no test
    // reads.
    public Action<string>? Steps { get; init; }

    public Exception? CommitException { get; init; }

    public Exception? DisposeException { get; init; }

    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection? DbConnection => _connection;

    public override void Commit()
    {
        _connection = null;
        Steps?.Invoke("commit");

        if (CommitException is not null)
        {
            throw CommitException;
        }
    }

    public override void Rollback()
    {
        _connection = null;
    }

    // The object now stands for a transaction of another connection.
    public void Recycle(DbConnection connection)
    {
        _connection = connection;
    }

    protected override void Dispose(bool disposing)
    {
        Steps?.Invoke("dispose");

        if (DisposeException is not null)
        {
            throw DisposeException;
        }

        base.Dispose(disposing);
    }
}
