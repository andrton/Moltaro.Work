using System.Data.Common;
using System.Reflection;
using Moltaro.Work.Measurements.Counting;

namespace Moltaro.Work.Measurements.Databases;

// A database of the program's own on the server of one provider, created empty and dropped by DisposeAsync, also after
// a measurement that failed. The program applies the schema through the provider's store, as an application does.
internal abstract class MeasuredDatabase : IAsyncDisposable
{
    protected MeasuredDatabase(DbDataSource dataSource)
    {
        DataSource = dataSource;
    }

    // The name of each database the program creates; a new one per run, so that runs never meet.
    protected static string NewName => "moltaro_work_measurements_" + Guid.NewGuid().ToString("N");

    // The data source of the database, for the transactions of the program and the stores over it.
    public DbDataSource DataSource { get; }

    // A new store of the provider over the data source, as a process of an application creates one.
    public IWorkStore CreateStore()
    {
        return CreateStore(DataSource);
    }

    // A new store of the provider over the given data source, whose connections are the provider's.
    public abstract IWorkStore CreateStore(DbDataSource dataSource);

    // Counts each command and each batch that the driver sends to the database until the result is disposed, as the
    // conformance suite counts them: a command is one, however many statements it holds, and BEGIN and COMMIT, which
    // each driver sends its own way, count as none. The program sends nothing else meanwhile, so what the driver of the
    // process sends is the measurement's.
    public abstract IDisposable CountCommands(Counter commands);

    // Whether the driver sends the begin of a transaction as a round trip of its own, as it sends a commit, or with the
    // transaction's first command.
    public abstract bool SendsBeginAlone { get; }

    // Whether the driver resets each connection it takes from the pool with a request of its own, before it hands the
    // connection out, or sends nothing for it until the connection's next request.
    public abstract bool ResetsWhenOpened { get; }

    // The product and the version of the server, read from it, never its host.
    public abstract Task<string> ReadServerAsync(CancellationToken cancellationToken);

    // The name and the version of the driver.
    public abstract string Driver { get; }

    // Disposes the data source and drops the database.
    public abstract ValueTask DisposeAsync();

    // The version of the driver's assembly as its package names it, without the commit that a build appends after '+'.
    protected static string VersionOf(Type driverType)
    {
        string? version = driverType.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (version is null)
        {
            return "unknown";
        }

        int commit = version.IndexOf('+', StringComparison.Ordinal);

        return commit < 0 ? version : version[..commit];
    }
}
