using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Conformance;
using Npgsql;

namespace Moltaro.Work.PostgreSql.Tests.Store;

// Two claims that race for one free scope, on PostgreSQL. The open transaction inserts the scope's row, as a claim does
// that found the scope free first and has not committed yet. The claim under test found the scope free as well, because
// its statement does not see that row: its insert of the row waits for that transaction, then leaves its item of the
// scope out if the transaction committed, with no unique violation, and takes it if the transaction rolled back. The
// item of the other scope is taken either way.
public sealed class ScopeRaceTests
{
    // How long the case waits for the claim to reach the transaction's row, so that a claim that never waits fails the
    // case instead of holding it.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private readonly PostgreSqlDatabase _database;

    public ScopeRaceTests(PostgreSqlDatabase database)
    {
        _database = database;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_claim_whose_scope_row_another_transaction_inserts_first_waits_for_it_and_leaves_its_item_out_only_if_it_committed(bool commit)
    {
        WorkClaimResult claimed = await ClaimBehindAnOpenScopeRowAsync(10, commit, TestContext.Current.CancellationToken);

        string[] expected = commit ? ["invoice-2"] : ["invoice-1", "invoice-2"];
        Assert.Equal(expected, claimed.Claims.Select(claim => claim.Item.Key).Order());
        Assert.False(claimed.MoreClaimable);
    }

    // A claim of one takes the contested item and reads the other scope's item beyond it. Lost to the other transaction,
    // the contested item is left out, and the claim, which took fewer than it asked for, reports no more claimable work,
    // although it read an item beyond its count.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_claim_of_one_that_loses_the_race_for_its_scope_takes_nothing_and_reports_no_more_claimable(bool commit)
    {
        WorkClaimResult claimed = await ClaimBehindAnOpenScopeRowAsync(1, commit, TestContext.Current.CancellationToken);

        if (commit)
        {
            Assert.Empty(claimed.Claims);
            Assert.False(claimed.MoreClaimable);
        }
        else
        {
            Assert.Equal("invoice-1", Assert.Single(claimed.Claims).Item.Key);
            Assert.True(claimed.MoreClaimable);
        }
    }

    // invoice-1 of customer-7 is due first and invoice-2 of customer-8 after it. An open transaction inserts the row of
    // customer-7; the claim of count starts, and once it waits for that row the transaction commits or rolls back.
    private async Task<WorkClaimResult> ClaimBehindAnOpenScopeRowAsync(int count, bool commit, CancellationToken cancellationToken)
    {
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing, new WorkQueueOptions { Scoped = true });
        IWorkStore store = _database.CreateStore();
        WorkEnqueueResult contested = await _database.EnqueueCommittedAsync(store, queue, "invoice-1", "customer-7", cancellationToken);
        await _database.EnqueueCommittedAsync(store, queue, "invoice-2", "customer-8", cancellationToken);
        Task<WorkClaimResult> claiming;

        await using (var connection = (NpgsqlConnection)await _database.OpenConnectionAsync(cancellationToken))
        {
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            await using (var insert = new NpgsqlCommand(
                "INSERT INTO moltaro_work_scope (queue, scope, item_id) VALUES (@queue, 'customer-7', @item)",
                connection,
                transaction))
            {
                insert.Parameters.Add(new NpgsqlParameter<string>("queue", queue.Name));
                insert.Parameters.Add(new NpgsqlParameter<long>("item", contested.ItemId));
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            claiming = store.ClaimAsync(queue, count, ConformanceDatabase.Lease, cancellationToken);

            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadline.CancelAfter(Deadline);
                await _database.WaitUntilBlockedAsync(connection, deadline.Token);
            }

            Assert.False(claiming.IsCompleted);

            if (commit)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        return await claiming;
    }
}
