using Microsoft.Extensions.DependencyInjection;
using Moltaro.Work.Hosting.Tests.Doubles;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Hosting.Tests.Arguments;

// The argument checks of AddWork, AddWorkWorker and AddWorkBatchWorker.
public sealed class ArgumentTests
{
    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    [Fact]
    public void AddWork_refuses_null_services()
    {
        Assert.Throws<ArgumentNullException>(
            "services",
            () => WorkServiceCollectionExtensions.AddWork(null!, _ => new HandOutWorkStore()));
    }

    [Fact]
    public void AddWork_refuses_a_null_store_factory()
    {
        Assert.Throws<ArgumentNullException>("createStore", () => new ServiceCollection().AddWork(null!));
    }

    [Fact]
    public void AddWorkWorker_refuses_null_services()
    {
        Assert.Throws<ArgumentNullException>(
            "services",
            () => WorkServiceCollectionExtensions.AddWorkWorker<CompletingHandler>(null!, Balances));
    }

    [Fact]
    public void AddWorkWorker_refuses_a_null_queue()
    {
        Assert.Throws<ArgumentNullException>(
            "queue",
            () => new ServiceCollection().AddWorkWorker<CompletingHandler>(null!));
    }

    [Fact]
    public void AddWorkBatchWorker_refuses_null_services()
    {
        Assert.Throws<ArgumentNullException>(
            "services",
            () => WorkServiceCollectionExtensions.AddWorkBatchWorker<CompletingBatchHandler>(null!, Balances));
    }

    [Fact]
    public void AddWorkBatchWorker_refuses_a_null_queue()
    {
        Assert.Throws<ArgumentNullException>(
            "queue",
            () => new ServiceCollection().AddWorkBatchWorker<CompletingBatchHandler>(null!));
    }
}
