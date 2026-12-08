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
}
