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
}
