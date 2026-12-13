using Moltaro.Work.PostgreSql.Tests.Database;
using Moltaro.Work.TestSupport.Probes;

namespace Moltaro.Work.PostgreSql.Tests.Probes;

public sealed class PostgreSqlOutcomeDeadlineProbes : OutcomeDeadlineProbes
{
    public PostgreSqlOutcomeDeadlineProbes(PostgreSqlDatabase database)
        : base(database)
    {
    }
}
