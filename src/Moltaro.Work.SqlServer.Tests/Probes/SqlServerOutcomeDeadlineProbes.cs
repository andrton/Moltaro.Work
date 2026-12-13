using Moltaro.Work.SqlServer.Tests.Database;
using Moltaro.Work.TestSupport.Probes;

namespace Moltaro.Work.SqlServer.Tests.Probes;

public sealed class SqlServerOutcomeDeadlineProbes : OutcomeDeadlineProbes
{
    public SqlServerOutcomeDeadlineProbes(SqlServerDatabase database)
        : base(database)
    {
    }
}
