using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.MySql.Tests.Store;
using Moltaro.Work.TestSupport.Probes;

namespace Moltaro.Work.MySql.Tests.Probes;

// The probes of the gauge of dead items, on MySQL. They run alone, because one of them bounds a look by wall-clock time.
[Collection<RunAloneCollection>]
public sealed class MySqlDeadItemsProbes : DeadItemsProbes, IClassFixture<MySqlDatabase>
{
    public MySqlDeadItemsProbes(MySqlDatabase database)
        : base(database)
    {
    }

    protected override string DeadBurstSql =>
        """
        SET SESSION cte_max_recursion_depth = 1000000;
        INSERT INTO moltaro_work_item (queue, state, payload, due_at, enqueued_at, attempts, claimed_at, finished_at, reason)
        WITH RECURSIVE numbers (g) AS (SELECT 1 UNION ALL SELECT g + 1 FROM numbers WHERE g < @count)
        SELECT @queue, 4, '{}', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), 1, UTC_TIMESTAMP(6),
            UTC_TIMESTAMP(6) - INTERVAL g * 1000 MICROSECOND, 'The file is gone.'
        FROM numbers
        """;
}
