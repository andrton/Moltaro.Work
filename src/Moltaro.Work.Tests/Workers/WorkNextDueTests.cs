using System.Reflection;
using System.Runtime.CompilerServices;

namespace Moltaro.Work.Tests.Workers;

// The checks of WorkNextDue, which a provider creates at each look.
public sealed class WorkNextDueTests
{
    // The compiler refuses an object initializer that leaves out a member that carries RequiredMemberAttribute. So a
    // store that builds WorkNextDue with an initializer of the five values of 0.3 no longer compiles, instead of
    // reporting a queue that keeps dead items as having none.
    [Fact]
    public void DeadItems_is_required_so_that_an_object_initializer_that_leaves_it_out_does_not_compile()
    {
        PropertyInfo deadItems = typeof(WorkNextDue).GetProperty(nameof(WorkNextDue.DeadItems))!;

        Assert.True(deadItems.IsDefined(typeof(RequiredMemberAttribute), inherit: false));
    }
}
