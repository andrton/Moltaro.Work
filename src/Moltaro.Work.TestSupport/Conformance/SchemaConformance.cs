using System.Data.Common;
using System.Globalization;

namespace Moltaro.Work.TestSupport.Conformance;

// The store applies its own schema where it is missing (decision D11 of the concept): it creates the version the store
// needs, changes nothing where that version is in place, refuses another version, and two calls at once both end with
// the schema in place; the check of the database refuses a database without it. Each case runs on an empty database of
// its own, because the run's database has the schema.
public abstract class SchemaConformance
{
    private readonly ConformanceDatabase _database;

    protected SchemaConformance(ConformanceDatabase database)
    {
        _database = database;
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Where_the_schema_is_missing_it_is_created_and_the_check_of_the_database_then_passes()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = empty.CreateStore();

        await store.ApplySchemaAsync(cancellationToken);

        await store.CheckDatabaseAsync(cancellationToken);
    }

    // The check does not apply the schema: a worker that starts before the application applied it is refused. Version 1
    // is the only version of the schema so far, the one every store needs.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Where_the_schema_is_missing_the_check_of_the_database_refuses_it_naming_the_version_it_needs()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore store = empty.CreateStore();

        Task check = store.CheckDatabaseAsync(cancellationToken);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => check);
        Assert.Contains("version 1", refused.Message, StringComparison.Ordinal);
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_second_call_changes_nothing()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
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

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Another_version_of_the_schema_is_refused()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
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

    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task Two_calls_at_once_both_end_with_the_schema_in_place()
    {
        Assert.SkipUnless(_database.StoreImplemented, SkipReason.NotImplemented);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using ConformanceDatabase empty = await _database.CreateEmptyDatabaseAsync(cancellationToken);
        IWorkStore first = empty.CreateStore();
        IWorkStore second = empty.CreateStore();

        await Task.WhenAll(first.ApplySchemaAsync(cancellationToken), second.ApplySchemaAsync(cancellationToken));

        await first.CheckDatabaseAsync(cancellationToken);
    }
}
