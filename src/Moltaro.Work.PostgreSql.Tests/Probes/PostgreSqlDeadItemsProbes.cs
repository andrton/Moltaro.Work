using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.PostgreSql.Tests.Store;
using Moltaro.Work.TestSupport.Probes;

namespace Moltaro.Work.PostgreSql.Tests.Probes;

// The probes of the gauge of dead items, on PostgreSQL. They run alone, because one of them bounds a look by
// wall-clock time.
[Collection<RunAloneCollection>]
public sealed class PostgreSqlDeadItemsProbes : DeadItemsProbes
{
    public PostgreSqlDeadItemsProbes(PostgreSqlDatabase database)
        : base(database)
    {
    }

    protected override string DeadBurstSql =>
        """
        INSERT INTO moltaro_work_item (queue, state, payload, due_at, enqueued_at, attempts, claimed_at, finished_at, reason)
        SELECT @queue, 4, '{}', now(), now(), 1, now(), now() - g * interval '1 millisecond', 'The file is gone.'
        FROM generate_series(1, @count) AS g
        """;
}
