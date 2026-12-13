using Moltaro.Work.MySql.Tests.Database;
using Moltaro.Work.TestSupport.Probes;

namespace Moltaro.Work.MySql.Tests.Probes;

public sealed class MySqlOutcomeDeadlineProbes : OutcomeDeadlineProbes, IClassFixture<MySqlDatabase>
{
    public MySqlOutcomeDeadlineProbes(MySqlDatabase database)
        : base(database)
    {
    }
}
