using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moltaro.Signals;
using Moltaro.Signals.Hosting;
using Moltaro.Work.Hosting.Tests.Doubles;
using Moltaro.Work.TestSupport;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Hosting.Tests.Registration;

// What AddWorkWorker registers: a worker of the queue in the generic host, over the container's client, with a scope
// per item and per report of a dead item, stopped with the application, and its log lines: a retry after a failed
// attempt, a dead item, a write the fence refused, a report that failed and a failure of the worker, and none for a
// deferred attempt.
public sealed class AddWorkWorkerTests
{
    private const string WorkerCategory = "Moltaro.Work.WorkWorker";

    private static readonly WorkQueue Balances = new("balances", WorkShapeEnum.Coalescing);

    // The same queue, declared with one attempt, so that a failure makes its item dead.
    private static readonly WorkQueue BalancesOnce =
        new("balances", WorkShapeEnum.Coalescing, new WorkQueueOptions { AttemptLimit = 1 });

    [Fact]
    public async Task A_worker_uses_a_client_that_the_application_registered_without_AddWork()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var handled = new HandledItems();
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Services.AddSignalHost(LoopbackSignalHost.Configure);
        builder.Services.AddSingleton(provider => new WorkClient(store, provider.GetRequiredService<ISignals>()));
        builder.Services.AddSingleton(handled);
        builder.Services.AddWorkWorker<CompletingHandler>(Balances);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        HandledItem item = await handled.NextStartedAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal(7, item.Item.Id);
    }

    [Fact]
    public async Task A_handler_runs_in_a_scope_of_its_own_for_every_item()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        store.HandOut(Balances, itemId: 8);
        var handled = new HandledItems();
        HostApplicationBuilder builder = CreateBuilder(store, handled);
        builder.Services.AddWorkWorker<CompletingHandler>(Balances);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        HandledItem first = await handled.NextStartedAsync(cancellationToken);
        HandledItem second = await handled.NextStartedAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal([7L, 8L], [first.Item.Id, second.Item.Id]);
        Assert.NotSame(first.Services, second.Services);
    }

    // In a queue whose HandleInTransaction is on, the handler resolved in its scope gets the attempt's transaction, the
    // one that the store began.
    [Fact(Skip = SkipReason.NotImplemented)]
    public async Task A_handler_resolved_in_its_scope_gets_the_transaction_of_the_attempt()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var queue = new WorkQueue("balances", WorkShapeEnum.Coalescing, new WorkQueueOptions { HandleInTransaction = true });
        var store = new HandOutWorkStore();
        store.HandOut(queue, itemId: 7);
        var handled = new HandledItems();
        HostApplicationBuilder builder = CreateBuilder(store, handled);
        builder.Services.AddWorkWorker<CompletingHandler>(queue);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        HandledItem item = await handled.NextStartedAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Same(Assert.Single(store.Begun), item.Item.Transaction!.DbTransaction);
    }

    // The handler gives the item up, and the report of the dead item reaches the same handler type, resolved in a scope
    // of its own.
    [Fact]
    public async Task A_handler_gets_the_report_of_a_dead_item_in_a_scope_of_its_own()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var handled = new HandledItems();
        HostApplicationBuilder builder = CreateBuilder(store, handled);
        builder.Services.AddWorkWorker<GivingUpHandler>(Balances);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        HandledItem attempt = await handled.NextStartedAsync(cancellationToken);
        ReportedItem report = await handled.NextReportedAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal(7, report.Item.Id);
        Assert.Equal(GivingUpHandler.Reason, report.Reason);
        Assert.NotSame(attempt.Services, report.Services);
    }

    [Fact]
    public async Task A_worker_stops_with_the_application_after_its_handlers_ended()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var handled = new HandledItems();
        HostApplicationBuilder builder = CreateBuilder(store, handled);
        builder.Services.AddWorkWorker<WaitingHandler>(Balances);
        using IHost host = builder.Build();
        await host.StartAsync(cancellationToken);
        HandledItem running = await handled.NextStartedAsync(cancellationToken);

        await host.StopAsync(cancellationToken);

        Assert.True(running.Token.IsCancellationRequested);
        Assert.True(handled.HasEnded(7));
    }

    [Fact]
    public void A_second_worker_of_one_queue_is_refused()
    {
        var services = new ServiceCollection();
        services.AddWorkWorker<CompletingHandler>(Balances);

        // Another declaration of the same queue name is the same queue.
        var sameName = new WorkQueue("balances", WorkShapeEnum.Coalescing);

        Assert.Throws<ArgumentException>("queue", () => services.AddWorkWorker<WaitingHandler>(sameName));
    }

    [Fact]
    public async Task An_attempt_whose_handler_threw_and_whose_item_is_retried_is_logged_as_a_warning_with_its_queue_item_and_attempt()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var logs = new RecordingLoggerProvider(WorkerCategory, LogLevel.Warning);
        HostApplicationBuilder builder = CreateBuilder(store, new HandledItems());
        builder.Logging.AddProvider(logs);
        builder.Services.AddWorkWorker<ThrowingHandler>(Balances);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        LogEntry entry = await logs.Entry.WaitAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal("balances", entry.Values["Queue"]);
        Assert.Equal(7L, entry.Values["ItemId"]);
        Assert.Equal(1, entry.Values["Attempt"]);
        Assert.Same(ThrowingHandler.Failure, entry.Exception);
    }

    // The handler waits until its token is cancelled, here at once by an attempt timeout of one millisecond, and then
    // throws.
    [Fact]
    public async Task An_attempt_that_ran_longer_than_its_timeout_is_logged_as_a_warning_with_a_TimeoutException()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var logs = new RecordingLoggerProvider(WorkerCategory, LogLevel.Warning);
        HostApplicationBuilder builder = CreateBuilder(store, new HandledItems());
        builder.Logging.AddProvider(logs);
        builder.Services.AddWorkWorker<WaitingHandler>(Balances, options => options.AttemptTimeout = TimeSpan.FromMilliseconds(1));
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        LogEntry entry = await logs.Entry.WaitAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal("balances", entry.Values["Queue"]);
        Assert.Equal(7L, entry.Values["ItemId"]);
        TimeoutException timeout = Assert.IsType<TimeoutException>(entry.Exception);
        Assert.Contains(nameof(WorkWorkerOptions.AttemptTimeout), timeout.Message, StringComparison.Ordinal);
    }

    // The item's first attempt is its last one.
    [Fact]
    public async Task A_dead_item_is_logged_as_an_error_with_its_queue_item_attempt_reason_and_exception()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(BalancesOnce, itemId: 7);
        var logs = new RecordingLoggerProvider(WorkerCategory, LogLevel.Error);
        HostApplicationBuilder builder = CreateBuilder(store, new HandledItems());
        builder.Logging.AddProvider(logs);
        builder.Services.AddWorkWorker<ThrowingHandler>(BalancesOnce);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        LogEntry entry = await logs.Entry.WaitAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal("balances", entry.Values["Queue"]);
        Assert.Equal(7L, entry.Values["ItemId"]);
        Assert.Equal(1, entry.Values["Attempt"]);
        Assert.Contains("The balance is locked.", (string?)entry.Values["Reason"], StringComparison.Ordinal);
        Assert.Same(ThrowingHandler.Failure, entry.Exception);
    }

    [Fact]
    public async Task A_write_that_the_fence_refused_is_logged_as_a_warning_with_its_queue_item_and_attempt()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore { RefusesWrites = true };
        store.HandOut(Balances, itemId: 7);
        var logs = new RecordingLoggerProvider(WorkerCategory, LogLevel.Warning);
        HostApplicationBuilder builder = CreateBuilder(store, new HandledItems());
        builder.Logging.AddProvider(logs);
        builder.Services.AddWorkWorker<CompletingHandler>(Balances);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        LogEntry entry = await logs.Entry.WaitAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal("balances", entry.Values["Queue"]);
        Assert.Equal(7L, entry.Values["ItemId"]);
        Assert.Equal(1, entry.Values["Attempt"]);
        Assert.Null(entry.Exception);
    }

    // The worker claims item 7, whose handler defers it, and then item 8, whose handler fails: the first line of the
    // worker at any level is the warning of item 8's retry, so the defer of item 7 wrote none.
    [Fact]
    public async Task A_deferred_attempt_writes_no_log_line()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        store.HandOut(Balances, itemId: 8);
        var logs = new RecordingLoggerProvider(WorkerCategory, level: null);
        HostApplicationBuilder builder = CreateBuilder(store, new HandledItems());
        builder.Logging.AddProvider(logs);
        builder.Services.AddWorkWorker<DeferringHandler>(Balances);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        LogEntry entry = await logs.Entry.WaitAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal(8L, entry.Values["ItemId"]);
        Assert.Same(ThrowingHandler.Failure, entry.Exception);
    }

    // The item's report fails after its give-up: the first warning of the worker is that of the report, the dead item
    // being an error.
    [Fact]
    public async Task A_report_whose_handler_threw_is_logged_as_a_warning_FailedReport_with_its_queue_item_and_exception()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var store = new HandOutWorkStore();
        store.HandOut(Balances, itemId: 7);
        var logs = new RecordingLoggerProvider(WorkerCategory, LogLevel.Warning);
        HostApplicationBuilder builder = CreateBuilder(store, new HandledItems());
        builder.Logging.AddProvider(logs);
        builder.Services.AddWorkWorker<FailingReportHandler>(Balances);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        LogEntry entry = await logs.Entry.WaitAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal(5, entry.EventId.Id);
        Assert.Equal("FailedReport", entry.EventId.Name);
        Assert.Equal("balances", entry.Values["Queue"]);
        Assert.Equal(7L, entry.Values["ItemId"]);
        Assert.Same(FailingReportHandler.Failure, entry.Exception);
    }

    [Fact]
    public async Task A_failure_of_the_worker_is_logged_as_an_error_with_its_queue()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var failure = new UnreachableDatabaseException();
        var store = new HandOutWorkStore { ClaimException = failure };

        // An item due at once, so that the worker claims, whatever the order of its first pass, and the claim fails.
        store.HandOut(Balances, itemId: 7);
        var logs = new RecordingLoggerProvider(WorkerCategory, LogLevel.Error);
        HostApplicationBuilder builder = CreateBuilder(store, new HandledItems());
        builder.Logging.AddProvider(logs);
        builder.Services.AddWorkWorker<CompletingHandler>(Balances);
        using IHost host = builder.Build();

        await host.StartAsync(cancellationToken);
        LogEntry entry = await logs.Entry.WaitAsync(cancellationToken);
        await host.StopAsync(cancellationToken);

        Assert.Equal("balances", entry.Values["Queue"]);
        Assert.Same(failure, entry.Exception);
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
