using System.Data.Common;
using System.Globalization;

namespace Moltaro.Work.TestSupport.Conformance;

// The store applies its own schema where it is missing or older (decision D11 of the concept): it applies the step of
// each version that the database lacks, up to the version the store needs, changes nothing where that version is in
// place, refuses another version, and calls at once all end with one version row, the one the store needs; the check of
// the database refuses a database without it or with an earlier version. A migration tool gets the script of each
// version. Each case runs on an empty database of its own, because the database has the schema.
public abstract class SchemaConformance
{
    private readonly ConformanceDatabase _database;

    protected SchemaConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact]
    public async Task Where_the_schema_is_missing_it_is_created_and_the_check_of_the_database_then_passes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = empty.CreateStore();

        await store.ApplySchemaAsync(cancellationToken);

        await store.CheckDatabaseAsync(cancellationToken);
    }

    // The check does not apply the schema: a worker that starts before the application applied it is refused. Version 2
    // is the version every store of this build needs.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Where_the_schema_is_missing_the_check_of_the_database_refuses_it_naming_the_version_it_needs()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = empty.CreateStore();

        Task check = store.CheckDatabaseAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => check);
        Assert.Contains("version 2", refused.Message, StringComparison.Ordinal);
    }

    // As a worker of 0.2 starts on a database that 0.1 created: the message says how to bring it up.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task The_check_of_the_database_refuses_version_1_naming_both_versions_and_how_to_bring_it_up()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await empty.ApplySchemaScriptAsync(1, cancellationToken);
        IWorkStore store = empty.CreateStore();

        Task check = store.CheckDatabaseAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => check);
        Assert.Contains("version 1", refused.Message, StringComparison.Ordinal);
        Assert.Contains("version 2", refused.Message, StringComparison.Ordinal);
        Assert.Contains("ApplySchemaAsync", refused.Message, StringComparison.Ordinal);
    }

    // The items that 0.1 left in the database stay, and the store claims them after the upgrade.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_database_of_version_1_with_items_is_brought_to_version_2_and_its_items_are_claimed_after_it()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await empty.ApplySchemaScriptAsync(1, cancellationToken);
        IWorkStore store = empty.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Log);
        WorkEnqueueResult first = await empty.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        WorkEnqueueResult second = await empty.EnqueueCommittedAsync(store, queue, "invoice-8", null, cancellationToken);

        await store.ApplySchemaAsync(cancellationToken);

        Assert.Equal([2], await empty.ReadSchemaVersionsAsync(cancellationToken));
        IReadOnlyList<WorkClaim> claims = (await store.ClaimAsync(queue, 10, ConformanceDatabase.Lease, cancellationToken)).Claims;
        Assert.Equal([first.ItemId, second.ItemId], claims.Select(claim => claim.Item.Id).Order());
    }

    [Fact]
    public async Task A_second_call_changes_nothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = empty.CreateStore();
        WorkQueue queue = ConformanceDatabase.CreateQueue(WorkShapeEnum.Coalescing);
        await store.ApplySchemaAsync(cancellationToken);
        WorkEnqueueResult first = await empty.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);

        await store.ApplySchemaAsync(cancellationToken);

        // The item of the first enqueue is still there, so a second enqueue of its key coalesces into it.
        WorkEnqueueResult second = await empty.EnqueueCommittedAsync(store, queue, "invoice-7", null, cancellationToken);
        Assert.Equal(WorkEnqueueStatusEnum.Coalesced, second.Status);
        Assert.Equal(first.ItemId, second.ItemId);
    }

    [Fact]
    public async Task Another_version_of_the_schema_is_refused()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = empty.CreateStore();
        await store.ApplySchemaAsync(cancellationToken);

        // The version the store needs, which it has just applied, and the one a later build of the library would leave
        // behind.
        int needed;

        await using (DbConnection connection = await empty.OpenConnectionAsync(cancellationToken))
        {
            await using (DbCommand read = connection.CreateCommand())
            {
                read.CommandText = "SELECT version FROM moltaro_work_schema";
                needed = Convert.ToInt32(await read.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            await using DbCommand later = connection.CreateCommand();
            later.CommandText = "UPDATE moltaro_work_schema SET version = version + 1";
            await later.ExecuteNonQueryAsync(cancellationToken);
        }

        Task apply = store.ApplySchemaAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => apply);
        Assert.Contains(needed.ToString(CultureInfo.InvariantCulture), refused.Message, StringComparison.Ordinal);
        Assert.Contains((needed + 1).ToString(CultureInfo.InvariantCulture), refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_calls_at_once_both_end_with_the_schema_in_place()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore first = empty.CreateStore();
        IWorkStore second = empty.CreateStore();

        await Task.WhenAll(first.ApplySchemaAsync(cancellationToken), second.ApplySchemaAsync(cancellationToken));

        await first.CheckDatabaseAsync(cancellationToken);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Two_calls_at_once_on_an_empty_database_end_with_one_version_row_which_is_2()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore first = empty.CreateStore();
        IWorkStore second = empty.CreateStore();

        await Task.WhenAll(first.ApplySchemaAsync(cancellationToken), second.ApplySchemaAsync(cancellationToken));

        Assert.Equal([2], await empty.ReadSchemaVersionsAsync(cancellationToken));
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Two_calls_at_once_on_a_database_of_version_1_end_with_one_version_row_which_is_2()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        await empty.ApplySchemaScriptAsync(1, cancellationToken);
        IWorkStore first = empty.CreateStore();
        IWorkStore second = empty.CreateStore();

        await Task.WhenAll(first.ApplySchemaAsync(cancellationToken), second.ApplySchemaAsync(cancellationToken));

        Assert.Equal([2], await empty.ReadSchemaVersionsAsync(cancellationToken));
    }

    // A migration tool applies each script once, in the order of the versions, without the store.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task The_scripts_of_versions_1_and_2_applied_in_order_give_a_database_that_the_check_accepts()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);

        await empty.ApplySchemaScriptAsync(1, cancellationToken);
        await empty.ApplySchemaScriptAsync(2, cancellationToken);

        await empty.CreateStore().CheckDatabaseAsync(cancellationToken);
    }

    [Fact]
    public void There_is_no_script_of_version_0_or_of_version_3()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _database.GetSchemaScript(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _database.GetSchemaScript(3));
    }
}
