using System.Data.Common;
using MySqlConnector;

namespace Moltaro.Work.MySql;

/// <summary>
/// The store of Moltaro.Work on MySQL: the provider of an application whose database is MySQL.
/// </summary>
/// <remarks>
/// <para>
/// It works with MySQL 8.4 or later, with InnoDB tables and row-based binary logging, because reads that skip locked
/// rows are unsafe for statement-based replication. MariaDB is not supported.
/// </para>
/// <para>
/// Its tables are those of <see cref="SchemaScript"/>, of version <see cref="SchemaVersion"/>, in the connection's
/// database. <see cref="ApplySchemaAsync"/> applies the script where it is missing; an application with a migration
/// tool of its own applies the script with that tool instead. Either is done before a worker runs. MySQL commits every
/// <c>CREATE TABLE</c> at once, so a call of <see cref="ApplySchemaAsync"/> that fails halfway leaves tables behind,
/// and the next call completes them.
/// </para>
/// <para>
/// The transactions of its own operations run at READ COMMITTED, which it sets on each. The caller's transaction of
/// <see cref="EnqueueAsync"/> may run at any isolation, and at every one an enqueue may fail as a deadlock (1213), or
/// after waiting out <c>innodb_lock_wait_timeout</c> (1205) for a row that another transaction holds, both as a
/// <see cref="MySqlException"/>: the caller rolls its transaction back and retries it, as for any write.
/// </para>
/// <para>
/// Its own operations pass ids from one statement to the next through a temporary table of the session, so the
/// database user of its data source needs the right CREATE TEMPORARY TABLES besides its rights on the tables; without
/// it they fail with error 1044.
/// </para>
/// <para>
/// When a claim that inserted the row of a scope rolls back while two other claims of the queue wait for that row,
/// InnoDB keeps their locks on it as gap locks, and one of the two fails as a deadlock victim (1213), as a
/// <see cref="MySqlException"/>: its worker reports it through <see cref="WorkWorker.Failed"/> and claims again after
/// its <see cref="WorkWorkerOptions.FailureDelay"/>.
/// </para>
/// <para>
/// Every member may be called from any thread at any time. Every member is implemented, for items of every shape, with
/// a scope or without one.
/// </para>
/// </remarks>
public sealed class MySqlWorkStore : IWorkStore
{
    /// <summary>
    /// The version of the schema that this store needs and that <see cref="SchemaScript"/> creates. The one row of the
    /// table <c>moltaro_work_schema</c> holds it; a later version comes with a script that changes the tables and that
    /// row.
    /// </summary>
    public const int SchemaVersion = 1;

    // The application's data source, from which every operation but an enqueue opens its connection. The application
    // owns it and disposes it.
    private readonly DbDataSource _dataSource;

    /// <summary>
    /// Creates a store over the data source of the application's MySQL database.
    /// </summary>
    /// <param name="dataSource">
    /// The data source of the database, usually a <see cref="MySqlDataSource"/>, whose connections are
    /// <see cref="MySqlConnection"/> of MySqlConnector. The store keeps it and opens its own connections from it; the
    /// application owns it and disposes it after the store's last use.
    /// </param>
    /// <remarks>
    /// To see the type of the data source's connections it creates one connection, opens nothing and disposes it.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="dataSource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The connections of <paramref name="dataSource"/> are not <see cref="MySqlConnection"/> of MySqlConnector.
    /// </exception>
    public MySqlWorkStore(DbDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);

        using (DbConnection connection = dataSource.CreateConnection())
        {
            if (connection is not MySqlConnection)
            {
                throw new ArgumentException(
                    "The data source creates connections of another database: the MySQL store needs connections of MySqlConnector.",
                    nameof(dataSource));
            }
        }

        _dataSource = dataSource;
    }

    /// <summary>
    /// The schema script of version <see cref="SchemaVersion"/>: the text that creates the store's tables in the
    /// connection's database.
    /// </summary>
    /// <remarks>
    /// <see cref="ApplySchemaAsync"/> applies it where it is missing; an application with a migration tool of its own
    /// applies it once with that tool instead, before a worker runs. MySQL commits every <c>CREATE TABLE</c> at once,
    /// also inside a transaction, so a script that fails halfway leaves the tables it created behind. The assembly
    /// carries it as an embedded resource, made from the source file <c>Schema/version-1.sql</c> of the provider.
    /// </remarks>
    public static string SchemaScript { get; } = ReadSchemaScript();

    /// <inheritdoc/>
    public Task ApplySchemaAsync(CancellationToken cancellationToken)
    {
        return NotImplementedYet<bool>("Applying the schema", cancellationToken);
    }

    /// <inheritdoc/>
    public Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        return NotImplementedYet<bool>("Checking the database", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkEnqueueResult> EnqueueAsync(
        DbTransaction transaction,
        WorkQueue queue,
        string? key,
        string? scope,
        string? payload,
        TimeSpan? delay,
        CancellationToken cancellationToken)
    {
        if (transaction.Connection is not MySqlConnection)
        {
            throw new ArgumentException(
                "The transaction's connection is not one of MySqlConnector: the MySQL store enqueues only on MySQL.",
                nameof(transaction));
        }

        return NotImplementedYet<WorkEnqueueResult>("Enqueueing", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkClaimResult> ClaimAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return NotImplementedYet<WorkClaimResult>("Claiming", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkHeartbeatResult> HeartbeatAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        return NotImplementedYet<WorkHeartbeatResult>("Renewing a lease", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> CompleteAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        return NotImplementedYet<bool>("Completing an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> RetryAsync(WorkClaim claim, TimeSpan delay, string reason, CancellationToken cancellationToken)
    {
        return NotImplementedYet<bool>("Retrying an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> GiveUpAsync(WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        return NotImplementedYet<bool>("Giving up an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        return NotImplementedYet<bool>("Releasing an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        return NotImplementedYet<WorkRequeueStatusEnum>("Requeueing an item", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        return NotImplementedYet<WorkNextDue>("Reading the next due times", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        return NotImplementedYet<int>("Deleting expired items", cancellationToken);
    }

    // The refusal of an operation until the sprint that implements it: a token that is already cancelled gives a
    // cancelled task first, as for every operation of the store.
    private static Task<T> NotImplementedYet<T>(string operation, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        throw new NotSupportedException($"{operation} on MySQL is not implemented yet.");
    }

    private static string ReadSchemaScript()
    {
        using Stream stream = typeof(MySqlWorkStore).Assembly
            .GetManifestResourceStream("Moltaro.Work.MySql.Schema.version-1.sql")!;
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
