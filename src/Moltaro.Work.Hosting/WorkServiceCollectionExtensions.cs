using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moltaro.Signals;

namespace Moltaro.Work.Hosting;

/// <summary>
/// Registers Moltaro.Work in a service container and a .NET generic host: the store of the provider and a
/// <see cref="WorkClient"/> over it, and a <see cref="WorkWorker"/> per queue with its handler or its batch handler.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="Moltaro.Signals.ISignals"/> of the container comes from <c>AddSignalHost</c> or
/// <c>AddSignalClient</c> of <c>Moltaro.Signals.Hosting</c>, which the application registers itself. A container
/// serves one store, one client and that one <see cref="Moltaro.Signals.ISignals"/>.
/// </para>
/// <para>
/// The methods change the <see cref="IServiceCollection"/>, which is not safe for concurrent use: an application calls
/// them while it builds its container, as every registration. A <see langword="null"/> argument that is not optional
/// gives <see cref="ArgumentNullException"/>, thrown by the call before anything is registered.
/// </para>
/// <para>
/// The workers write log lines through the container's <see cref="Microsoft.Extensions.Logging.ILoggerFactory"/>,
/// from <see cref="WorkWorker.AttemptEnded"/> and <see cref="WorkWorker.Failed"/>. The named values are structured
/// properties; the message text is not part of the contract. The exception of a line written from
/// <see cref="WorkWorker.AttemptEnded"/> is <see cref="WorkAttemptEndedEventArgs.Exception"/> of its attempt. A
/// completed attempt, a released one, a deferred one and a retry that the handler asked for write nothing.
/// </para>
/// <list type="table">
/// <listheader>
/// <term>Category and level</term>
/// <description>When, and its values</description>
/// </listheader>
/// <item>
/// <term><c>Moltaro.Work.WorkWorker</c>, Warning</term>
/// <description>
/// An attempt failed, and its item is retried: the handler threw, returned no result, or ran longer than its attempt
/// timeout. It is written for every retried attempt whose exception is set; <c>Queue</c>, <c>ItemId</c>,
/// <c>Attempt</c>, and the exception.
/// </description>
/// </item>
/// <item>
/// <term><c>Moltaro.Work.WorkWorker</c>, Error</term>
/// <description>
/// An item is dead; <c>Queue</c>, <c>ItemId</c>, <c>Attempt</c>, <c>Reason</c>, and the exception when it is set.
/// </description>
/// </item>
/// <item>
/// <term><c>Moltaro.Work.WorkWorker</c>, Warning</term>
/// <description>
/// The fence refused a write of the worker, because the lease of the attempt was lost and the item has a new holder;
/// <c>Queue</c>, <c>ItemId</c>, <c>Attempt</c>, and the exception when it is set.
/// </description>
/// </item>
/// <item>
/// <term><c>Moltaro.Work.WorkWorker</c>, Error</term>
/// <description>
/// A statement of the worker failed: it raised <see cref="WorkWorker.Failed"/> without an item; <c>Queue</c>, and the
/// exception.
/// </description>
/// </item>
/// <item>
/// <term><c>Moltaro.Work.WorkWorker</c>, Warning</term>
/// <description>
/// The report of a dead item failed: the worker raised <see cref="WorkWorker.Failed"/> with the item, because
/// <see cref="IWorkHandler.HandleDeadAsync"/>, or <see cref="IWorkBatchHandler.HandleDeadAsync"/>, threw or returned no
/// task, and the report is taken again after its lease; <c>Queue</c>, <c>ItemId</c>, and the exception.
/// </description>
/// </item>
/// </list>
/// </remarks>
public static class WorkServiceCollectionExtensions
{
    /// <summary>
    /// Registers the store that <paramref name="createStore"/> makes and a <see cref="WorkClient"/> over it and the
    /// container's <see cref="Moltaro.Signals.ISignals"/>, both as singletons.
    /// </summary>
    /// <param name="services">The container to register in.</param>
    /// <param name="createStore">
    /// Makes the store of the provider of the application's database, such as a <c>PostgreSqlWorkStore</c> over the
    /// application's data source. It is called once, when the store or the client is first resolved.
    /// </param>
    /// <returns><paramref name="services"/>.</returns>
    /// <remarks>
    /// <para>
    /// The <see cref="IWorkStore"/> is registered as the one object that <paramref name="createStore"/> makes, and the
    /// <see cref="WorkClient"/> over it as one object too, which the application resolves to enqueue in its
    /// transactions and which the workers of <see cref="AddWorkWorker{THandler}"/> use.
    /// </para>
    /// <para>
    /// The client's clock is <see cref="TimeProvider.System"/>, the default clock of the
    /// <see cref="Moltaro.Signals.ISignals"/> that <c>Moltaro.Signals.Hosting</c> 0.1.0 registers, so that it is the
    /// clock of that <see cref="Moltaro.Signals.ISignals"/>, as the constructor of <see cref="WorkClient"/> requires.
    /// An application that gives its <see cref="Moltaro.Signals.ISignals"/> another clock creates the
    /// <see cref="WorkClient"/> itself, with that clock, and registers it instead of calling this method.
    /// </para>
    /// <para>
    /// The <see cref="Moltaro.Signals.ISignals"/> comes from <c>AddSignalHost</c> or <c>AddSignalClient</c> of
    /// <c>Moltaro.Signals.Hosting</c>. A container without one fails when the client is resolved. The application owns
    /// and disposes what the store uses, such as its data source.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// Thrown by the call: <paramref name="services"/> or <paramref name="createStore"/> is <see langword="null"/>.
    /// </exception>
    public static IServiceCollection AddWork(this IServiceCollection services, Func<IServiceProvider, IWorkStore> createStore)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(createStore);

        services.AddSingleton(createStore);

        // The clock is the client's default, TimeProvider.System, the clock of the ISignals of Moltaro.Signals.Hosting.
        services.AddSingleton(provider => new WorkClient(
            provider.GetRequiredService<IWorkStore>(),
            provider.GetRequiredService<ISignals>()));

        return services;
    }

    /// <summary>
    /// Registers a worker of a queue, which runs from the start of the application until it stops, and the handler of
    /// its items.
    /// </summary>
    /// <typeparam name="THandler">
    /// The handler of the queue's items, resolved from the container for every item and for every report of a dead
    /// item.
    /// </typeparam>
    /// <param name="services">The container to register in.</param>
    /// <param name="queue">The queue whose items the worker handles.</param>
    /// <param name="configure">
    /// Fills the options of the worker when the worker is created; <see langword="null"/> keeps the defaults of
    /// <see cref="WorkWorkerOptions"/>.
    /// </param>
    /// <returns><paramref name="services"/>.</returns>
    /// <remarks>
    /// <para>
    /// It registers <typeparamref name="THandler"/> as scoped, unless it is registered already, and a hosted service.
    /// When the hosted service is resolved, it creates a <see cref="WorkWorker"/> of <paramref name="queue"/> over the
    /// container's <see cref="WorkClient"/>, whether <see cref="AddWork"/> or the application itself registered it,
    /// with the options that <paramref name="configure"/> fills. A container without a <see cref="WorkClient"/>, and
    /// options that the constructor of <see cref="WorkWorker"/> refuses, fail the start of the application.
    /// </para>
    /// <para>
    /// For every item, and for every report of a dead item, the worker creates a scope of its own and resolves
    /// <typeparamref name="THandler"/> in it, so that the handler and its scoped services serve that one attempt or
    /// report.
    /// </para>
    /// <para>
    /// The worker runs from the start of the application until the application stops. When it stops, the worker stops
    /// as <see cref="WorkWorker.RunAsync"/> says: it cancels the token of every running handler and waits for each,
    /// bounded by the host's shutdown timeout.
    /// </para>
    /// <para>
    /// It writes the log lines that the remarks of <see cref="WorkServiceCollectionExtensions"/> name.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// Thrown by the call: <paramref name="services"/> or <paramref name="queue"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: <paramref name="services"/> already has a worker of a queue with the name of
    /// <paramref name="queue"/>, of either kind: one of this method or one of
    /// <see cref="AddWorkBatchWorker{THandler}"/>.
    /// </exception>
    public static IServiceCollection AddWorkWorker<THandler>(
        this IServiceCollection services,
        WorkQueue queue,
        Action<WorkWorkerOptions>? configure = null)
        where THandler : class, IWorkHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(queue);

        return AddWorker<THandler>(
            services,
            queue,
            configure,
            (client, scopes, options) => new WorkWorker(client, queue, new ScopedWorkHandler<THandler>(scopes), options));
    }

    /// <summary>
    /// Registers a worker of a queue over a batch handler, which runs from the start of the application until it stops,
    /// and the batch handler of its items.
    /// </summary>
    /// <typeparam name="THandler">
    /// The batch handler of the queue's items, resolved from the container for every batch and for every report of a
    /// dead item.
    /// </typeparam>
    /// <param name="services">The container to register in.</param>
    /// <param name="queue">The queue whose items the worker handles.</param>
    /// <param name="configure">
    /// Fills the options of the worker when the worker is created, such as its
    /// <see cref="WorkWorkerOptions.BatchSize"/>; <see langword="null"/> keeps the defaults of
    /// <see cref="WorkWorkerOptions"/>, whose batch size of 1 gives the handler one item per call.
    /// </param>
    /// <returns><paramref name="services"/>.</returns>
    /// <remarks>
    /// <para>
    /// It registers as <see cref="AddWorkWorker{THandler}"/> does: <typeparamref name="THandler"/> as scoped, unless it
    /// is registered already, and a hosted service, which creates a <see cref="WorkWorker"/> of
    /// <paramref name="queue"/> over the batch handler when it is resolved. A container without a
    /// <see cref="WorkClient"/>, and options or a queue that the constructor of <see cref="WorkWorker"/> refuses, such as
    /// a queue whose <see cref="WorkQueue.HandleInTransaction"/> is on, fail the start of the application.
    /// </para>
    /// <para>
    /// For every batch, and for every report of a dead item, the worker creates a scope of its own and resolves
    /// <typeparamref name="THandler"/> in it, so that the handler and its scoped services serve that one call.
    /// </para>
    /// <para>
    /// The worker runs and stops as the one of <see cref="AddWorkWorker{THandler}"/>, and writes the same log lines,
    /// one per item, and one <c>FailedWorker</c> line per outcome command that failed.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// Thrown by the call: <paramref name="services"/> or <paramref name="queue"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown by the call: <paramref name="services"/> already has a worker of a queue with the name of
    /// <paramref name="queue"/>, of either kind: one of this method or one of <see cref="AddWorkWorker{THandler}"/>.
    /// </exception>
    public static IServiceCollection AddWorkBatchWorker<THandler>(
        this IServiceCollection services,
        WorkQueue queue,
        Action<WorkWorkerOptions>? configure = null)
        where THandler : class, IWorkBatchHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(queue);

        return AddWorker<THandler>(
            services,
            queue,
            configure,
            (client, scopes, options) => new WorkWorker(client, queue, new ScopedWorkBatchHandler<THandler>(scopes), options));
    }

    // Registers a worker of either kind, which createWorker makes over the container's client, the scopes of its
    // handler and the options that configure fills. The service of each worker is registered under the name of its
    // queue, by which a second worker is found and refused before anything is registered.
    private static IServiceCollection AddWorker<THandler>(
        IServiceCollection services,
        WorkQueue queue,
        Action<WorkWorkerOptions>? configure,
        Func<WorkClient, IServiceScopeFactory, WorkWorkerOptions, WorkWorker> createWorker)
        where THandler : class
    {
        bool registered = services.Any(
            descriptor => descriptor.ServiceType == typeof(WorkWorkerService) && Equals(descriptor.ServiceKey, queue.Name));

        if (registered)
        {
            throw new ArgumentException($"The container already has a worker of the queue {queue.Name}.", nameof(queue));
        }

        services.TryAddScoped<THandler>();

        services.AddKeyedSingleton(queue.Name, (provider, _) =>
        {
            var options = new WorkWorkerOptions();
            configure?.Invoke(options);

            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var worker = createWorker(provider.GetRequiredService<WorkClient>(), scopes, options);

            return new WorkWorkerService(worker, provider.GetRequiredService<ILoggerFactory>());
        });

        services.AddSingleton<IHostedService>(provider => provider.GetRequiredKeyedService<WorkWorkerService>(queue.Name));

        return services;
    }
}
