using EventStoreCore.Abstractions;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace EventStoreCore;

/// <summary>
/// Registers standalone EF entity-outbox capture, readers, subscriptions, and dispatch.
/// </summary>
public static class EntityOutboxServiceCollectionExtensions
{
    /// <summary>
    /// Adds entity change capture, provider-specific commit ordering for generated outbox sequences,
    /// and an <see cref="IOutboxReader" /> for an existing EF context.
    /// </summary>
    /// <remarks>
    /// Calls for different entities compose per context. Configure all rules for an entity in
    /// one call. Serializer settings are cumulative in registration order for that context.
    /// Registration can precede or follow <c>AddEventStore</c>. Both share event names,
    /// aliases and upcasters. The event store selects the schema version for stream events.
    /// Outbox rows have no schema version. Use <see cref="IEntityOutboxBuilder.UseLegacySchema" />
    /// only for a verified range of historical messages sharing one logical name and schema.
    /// Each dispatcher uses its context's reader. The default <see cref="IOutboxReader" />
    /// uses the first registered outbox context.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Another call configured the same entity or a conflicting legacy schema for this context.
    /// </exception>
    /// <typeparam name="TDbContext">The context containing the application entities and outbox tables.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">The entity capture configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddEntityOutbox<TDbContext>(
        this IServiceCollection services,
        Action<IEntityOutboxBuilder> configure)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var previous = services.SingleOrDefault(descriptor =>
            descriptor.ServiceType == typeof(EntityOutboxRegistry<TDbContext>));
        var builder = new EntityOutboxBuilder<TDbContext>(
            services, previous?.ImplementationInstance as EntityOutboxRegistry<TDbContext>);
        configure(builder);
        var registry = builder.Build();

        if (previous is not null)
        {
            services.Replace(ServiceDescriptor.Singleton(registry));
            return services;
        }

        services.AddSingleton(registry);
        services.TryAddSingleton<EntityOutboxCapture<TDbContext>>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEventTypeRegistry();
        SequenceCommitOrder.AddServices(services);

        services.AddDbContext<TDbContext>((sp, options) =>
        {
            options.AddInterceptors(new EntityOutboxInterceptor<TDbContext>(
                sp.GetRequiredService<EntityOutboxCapture<TDbContext>>(),
                sp.GetRequiredService<SequenceCommitOrderInterceptor>(),
                sp.GetService<InlineEventHandlerConfiguration<TDbContext>>() is not null));
            SequenceCommitOrder.Configure(sp, options);
        });

        services.TryAddScoped<EntityOutboxReader<TDbContext>>();
        services.TryAddScoped<IOutboxReader>(sp => sp.GetRequiredService<EntityOutboxReader<TDbContext>>());
        return services;
    }

    /// <summary>
    /// Registers a custom outbox subscription.
    /// </summary>
    /// <typeparam name="TSubscription">The outbox subscription implementation.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddOutboxSubscription<TSubscription>(this IServiceCollection services)
        where TSubscription : class, IOutboxSubscription
    {
        return services.AddOutboxSubscription<TSubscription>(_ => { });
    }

    /// <summary>
    /// Registers a custom outbox subscription with a stable logical identity.
    /// </summary>
    /// <typeparam name="TSubscription">The outbox subscription implementation.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">The subscription registration configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddOutboxSubscription<TSubscription>(
        this IServiceCollection services,
        Action<OutboxSubscriptionRegistrationOptions> configure)
        where TSubscription : class, IOutboxSubscription
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new OutboxSubscriptionRegistrationOptions();
        configure(options);
        var name = string.IsNullOrWhiteSpace(options.Name)
            ? typeof(TSubscription).AssemblyQualifiedName!
            : options.Name.Trim();
        EnsureRegistrationIsUnique(services, name, typeof(TSubscription));

        services.TryAddScoped<TSubscription>();
        services.AddScoped<IOutboxSubscription>(sp => sp.GetRequiredService<TSubscription>());
        services.AddSingleton(new OutboxSubscriptionRegistration(
            name,
            typeof(TSubscription),
            options,
            sp => sp.GetRequiredService<TSubscription>()));
        return services;
    }

    /// <summary>
    /// Registers a strongly typed custom outbox subscription.
    /// </summary>
    /// <typeparam name="TSubscription">The outbox subscription implementation.</typeparam>
    /// <typeparam name="TEvent">The handled outbox event payload type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional subscription registration configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddOutboxSubscription<TSubscription, TEvent>(
        this IServiceCollection services,
        Action<OutboxSubscriptionRegistrationOptions>? configure = null)
        where TSubscription : class, IOutboxSubscription<TEvent>
        where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new OutboxSubscriptionRegistrationOptions();
        configure?.Invoke(options);
        options.IncludeEventType(typeof(TEvent));
        var name = string.IsNullOrWhiteSpace(options.Name)
            ? typeof(TSubscription).AssemblyQualifiedName!
            : options.Name.Trim();
        EnsureRegistrationIsUnique(services, name, typeof(TSubscription));

        services.TryAddScoped<TSubscription>();
        services.AddScoped<IOutboxSubscription>(sp =>
            new TypedOutboxSubscriptionAdapter<TSubscription, TEvent>(
                sp.GetRequiredService<TSubscription>()));
        services.AddSingleton(new OutboxSubscriptionRegistration(
            name,
            typeof(TSubscription),
            options,
            sp => new TypedOutboxSubscriptionAdapter<TSubscription, TEvent>(
                sp.GetRequiredService<TSubscription>())));
        return services;
    }

    /// <summary>
    /// Adds the hosted outbox dispatcher using the registered distributed lock provider.
    /// </summary>
    /// <remarks>
    /// Resolve <see cref="EntityOutboxManager{TDbContext}" /> in a scope to manage this context.
    /// The default <see cref="IOutboxSubscriptionManager" /> uses the first registered dispatcher.
    /// </remarks>
    /// <typeparam name="TDbContext">The context containing the outbox tables.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional daemon configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddEntityOutboxDaemon<TDbContext>(
        this IServiceCollection services,
        Action<EntityOutboxOptions>? configure = null)
        where TDbContext : DbContext
    {
        return services.AddEntityOutboxDaemon<TDbContext>(
            sp => sp.GetRequiredService<IDistributedLockProvider>(),
            configure);
    }

    /// <summary>
    /// Adds the hosted outbox dispatcher using a custom distributed lock provider.
    /// </summary>
    /// <remarks>
    /// Resolve <see cref="EntityOutboxManager{TDbContext}" /> in a scope to manage this context.
    /// The default <see cref="IOutboxSubscriptionManager" /> uses the first registered dispatcher.
    /// </remarks>
    /// <typeparam name="TDbContext">The context containing the outbox tables.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="lockProviderFactory">Creates the distributed lock provider.</param>
    /// <param name="configure">Optional daemon configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddEntityOutboxDaemon<TDbContext>(
        this IServiceCollection services,
        Func<IServiceProvider, IDistributedLockProvider> lockProviderFactory,
        Action<EntityOutboxOptions>? configure = null)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(lockProviderFactory);

        services.TryAddSingleton(lockProviderFactory);
        services.TryAddSingleton<DaemonHealthMonitor>();
        services.Configure<EntityOutboxOptions>(options => configure?.Invoke(options));
        services.TryAddSingleton<EntityOutboxDaemon<TDbContext>>();
        services.TryAddScoped<EntityOutboxManager<TDbContext>>(sp =>
            new EntityOutboxManager<TDbContext>(
                sp.GetRequiredService<TDbContext>(),
                sp.GetRequiredService<IDistributedLockProvider>(),
                sp.GetServices<OutboxSubscriptionRegistration>(),
                sp.GetRequiredService<ILogger<EntityOutboxManager<TDbContext>>>()));
        services.TryAddScoped<IOutboxSubscriptionManager>(sp =>
            sp.GetRequiredService<EntityOutboxManager<TDbContext>>());
        services.AddHostedService(sp => sp.GetRequiredService<EntityOutboxDaemon<TDbContext>>());
        return services;
    }

    private static void EnsureRegistrationIsUnique(
        IServiceCollection services,
        string name,
        Type subscriptionType)
    {
        var registrations = services
            .Where(descriptor => descriptor.ServiceType == typeof(OutboxSubscriptionRegistration))
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<OutboxSubscriptionRegistration>()
            .ToArray();
        if (registrations.Any(registration =>
                string.Equals(registration.Name, name, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"An outbox subscription with logical name '{name}' is already registered.");
        }

        if (registrations.Any(registration =>
                registration.SubscriptionType == subscriptionType))
        {
            throw new InvalidOperationException(
                $"Outbox subscription type '{subscriptionType}' is already registered.");
        }
    }
}
