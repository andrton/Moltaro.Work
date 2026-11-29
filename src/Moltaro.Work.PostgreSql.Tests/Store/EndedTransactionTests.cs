using System.Data.Common;
using Moltaro.Signals;
using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using Moltaro.Work.TestSupport.Doubles;
using Npgsql;

namespace Moltaro.Work.PostgreSql.Tests.Store;

// An enqueue through a WorkTransaction whose Npgsql transaction has ended. Npgsql keeps the connection of a
// transaction after its commit or rollback, so the core's check of the connection passes and Npgsql refuses the
// command; once the transaction is disposed, Npgsql may hand the same object to a transaction of another connection,
// and the core's check refuses the enqueue by the call. Neither writes anything.
public sealed class EndedTransactionTests
{
    private readonly PostgreSqlDatabase _database;

    public EndedTransactionTests(PostgreSqlDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task An_enqueue_after_the_commit_is_refused_by_Npgsql_and_writes_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        IWorkStore store = _database.CreateStore();
        await using SignalHost signals = LoopbackSignalHost.Create();
        var client = new WorkClient(store, signals);

        await using (DbConnection connection = await _database.OpenConnectionAsync(cancellationToken))
        {
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            WorkTransaction work = client.Join(transaction);
            await transaction.CommitAsync(cancellationToken);

            // The call returns a task, which Npgsql's refusal faults.
            Task<WorkEnqueueResult> enqueue = work.EnqueueAsync(queue, key: "invoice-7", cancellationToken: cancellationToken);

            await Assert.ThrowsAsync<InvalidOperationException>(() => enqueue);
        }

        WorkEnqueueResult later = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, later.Status);
    }

    // A data source of one connection, so that the next transaction gets the pool's one connection and with it the
    // transaction object of the first.
    [Fact]
    public async Task An_enqueue_through_a_transaction_object_that_Npgsql_handed_to_another_connection_is_refused_by_the_call()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(_database.ConnectionString) { MaxPoolSize = 1 });
        var store = new PostgreSqlWorkStore(dataSource);
        await using SignalHost signals = LoopbackSignalHost.Create();
        var client = new WorkClient(store, signals);
        WorkTransaction work;
        NpgsqlTransaction ended;

        await using (NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            ended = await connection.BeginTransactionAsync(cancellationToken);
            work = client.Join(ended);
            await ended.CommitAsync(cancellationToken);
            await ended.DisposeAsync();
        }

        await using (NpgsqlConnection other = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            await using NpgsqlTransaction next = await other.BeginTransactionAsync(cancellationToken);
            Assert.Same(ended, next);

            Assert.Throws<InvalidOperationException>(
                () => { _ = work.EnqueueAsync(queue, key: "invoice-7", cancellationToken: cancellationToken); });
            await next.CommitAsync(cancellationToken);
        }

        WorkEnqueueResult later = await _database.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Added, later.Status);
    }
}
