using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moltaro.Signals.Hosting;
using Moltaro.Work.Hosting.Tests.Doubles;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Hosting.Tests.Registration;

// What AddWorkBatchWorker registers: a worker of the queue over a batch handler, with a scope per batch and per report
// of a dead item; one worker per queue, of either kind; and a queue that a batch worker refuses fails the start.
public sealed class AddWorkBatchWorkerTests
{
    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    // One lane of two: items 7 and 8 come in one call, 9 and 10 in the next, each call in a scope of its own.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_batch_handler_runs_in_a_scope_of_its_own_for_every_batch()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();

        foreach (long itemId in new long[] { 7, 8, 9, 10 })
        {
            store.HandOut(Balances, itemId);
        }

        var handled = new HandledItems();
        HostApplicationBuilder builder = CreateBuilder(store, handled);
        builder.Services.AddWorkBatchWorker<CompletingBatchHandler>(Balances, options => options.BatchSize = 2);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        var items = new List<HandledItem>();

        for (int index = 0; index < 4; index++)
        {
            items.Add(await handled.NextStartedAsync(cancellationToken));
        }

        await host.StopAsync(cancellationToken);

        Assert.Equal([7L, 8L, 9L, 10L], items.Select(item => item.Item.Id));
        Assert.Same(items[0].Services, items[1].Services);
        Assert.Same(items[2].Services, items[3].Services);
        Assert.NotSame(items[0].Services, items[2].Services);
    }

    // The handler gives the item up, and the report of the dead item reaches the same handler type, resolved in a scope
    // of its own.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_batch_handler_gets_the_report_of_a_dead_item_in_a_scope_of_its_own()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var handled = new HandledItems();
        HostApplicationBuilder builder = CreateBuilder(store, handled);
        builder.Services.AddWorkBatchWorker<GivingUpBatchHandler>(Balances, options => options.BatchSize = 10);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        HandledItem attempt = await handled.NextStartedAsync(cancellationToken);
        ReportedItem report = await handled.NextReportedAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal(7, report.Item.Id);
        Assert.Equal(GivingUpBatchHandler.Reason, report.Reason);
        Assert.NotSame(attempt.Services, report.Services);
    }

    [Fact]
    public void A_batch_worker_of_a_queue_that_has_a_worker_is_refused()
    {
        var services = new ServiceCollection();
        services.AddWorkWorker<CompletingHandler>(Balances);

        // Another declaration of the same queue name is the same queue.
        var sameName = new WorkQueue("balances", WorkShapeEnum.Coalescing);

        Assert.Throws<ArgumentException>("queue", () => services.AddWorkBatchWorker<CompletingBatchHandler>(sameName));
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public void A_worker_or_a_batch_worker_of_a_queue_that_has_a_batch_worker_is_refused()
    {
        var services = new ServiceCollection();
        services.AddWorkBatchWorker<CompletingBatchHandler>(Balances);
        var sameName = new WorkQueue("balances", WorkShapeEnum.Coalescing);

        Assert.Throws<ArgumentException>("queue", () => services.AddWorkWorker<CompletingHandler>(sameName));
        Assert.Throws<ArgumentException>("queue", () => services.AddWorkBatchWorker<GivingUpBatchHandler>(sameName));
    }

    // The constructor of the worker refuses the queue when the host starts the worker's service.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_batch_worker_of_a_queue_whose_HandleInTransaction_is_on_fails_the_start()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var queue = new WorkQueue("balances", WorkShapeEnum.Coalescing, new WorkQueueOptions { HandleInTransaction = true });
        HostApplicationBuilder builder = CreateBuilder(new HandOutWorkStore(), new HandledItems());
        builder.Services.AddWorkBatchWorker<CompletingBatchHandler>(queue);
        using IHost host = builder.Build();

        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(() => host.StartAsync(cancellationToken));

        Assert.Equal("queue", refused.ParamName);
    }

    // A generic host with the signals of the process, the store through AddWork, and what the handlers saw.
    private static HostApplicationBuilder CreateBuilder(HandOutWorkStore store, HandledItems handled)
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Services.AddSignalHost(LoopbackSignalHost.Configure);
        builder.Services.AddWork(_ => store);
        builder.Services.AddSingleton(handled);

        return builder;
    }
}
