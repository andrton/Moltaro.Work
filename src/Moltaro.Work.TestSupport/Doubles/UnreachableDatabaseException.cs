using System.Data.Common;

namespace Moltaro.Work.TestSupport.Doubles;

// The driver's error of a database that cannot be reached, which a test has HandOutWorkStore report for a statement.
public sealed class UnreachableDatabaseException : DbException
{
    public UnreachableDatabaseException()
        : base("The database of the test cannot be reached.")
    {
    }
}
