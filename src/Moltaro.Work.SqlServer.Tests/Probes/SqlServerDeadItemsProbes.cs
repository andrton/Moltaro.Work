using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.SqlServer.Tests.Store;
using Moltaro.Work.TestSupport.Probes;

namespace Moltaro.Work.SqlServer.Tests.Probes;

// The probes of the gauge of dead items, on SQL Server. They run alone, because one of them bounds a look by
// wall-clock time.
[Collection<RunAloneCollection>]
public sealed class SqlServerDeadItemsProbes : DeadItemsProbes
{
    public SqlServerDeadItemsProbes(SqlServerDatabase database)
        : base(database)
    {
    }

    protected override string DeadBurstSql =>
        """
        INSERT INTO moltaro_work_item (queue, state, payload, due_at, enqueued_at, attempts, claimed_at, finished_at, reason)
        SELECT @queue, 4, N'{}', SYSUTCDATETIME(), SYSUTCDATETIME(), 1, SYSUTCDATETIME(), DATEADD(millisecond, -g, SYSUTCDATETIME()),
            N'The file is gone.'
        FROM (
            SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS g
            FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
        ) AS numbers
        """;
}
