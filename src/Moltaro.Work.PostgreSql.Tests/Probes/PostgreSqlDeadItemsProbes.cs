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
}
