using System.Data.Common;
using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using Npgsql;

namespace Moltaro.Work.PostgreSql.Tests.Store;

public sealed class TransactionSettingsTests(PostgreSqlDatabase database)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_claim_and_its_outcome_send_no_notices(bool scoped)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = scoped });
        await database.EnqueueCommittedAsync(database.CreateStore(), queue, "invoice", scoped ? "customer" : null, token);

        var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Options = "-c default_transaction_isolation=serializable -c client_min_messages=notice",
        };
        await using var pool = NpgsqlDataSource.Create(settings.ConnectionString);
        await using var source = new NoticeDataSource(pool);
        var store = new PostgreSqlWorkStore(source);

        WorkClaimResult claimed = await store.ClaimAsync(queue, 1, ConformanceDatabase.Lease, token);
        var outcome = new WorkOutcome(Assert.Single(claimed.Claims), WorkOutcomeKindEnum.Complete);
        WorkOutcomeResult result = await store.WriteOutcomesAsync([outcome], token);

        Assert.Equal([true], result.Written);
        Assert.Empty(source.Notices);
    }

    // Notice belongs to each logical connection, even when both operations reuse a physical connection.
    private sealed class NoticeDataSource(NpgsqlDataSource pool) : DbDataSource
    {
        public List<string> Notices { get; } = [];

        public override string ConnectionString => pool.ConnectionString;

        protected override DbConnection CreateDbConnection()
        {
            NpgsqlConnection connection = pool.CreateConnection();
            connection.Notice += (_, args) => Notices.Add(args.Notice.MessageText);
            return connection;
        }
    }
}
