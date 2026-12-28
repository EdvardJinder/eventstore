using EventStoreCore.Abstractions;
using EventStoreCore.Scheduling;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EventStoreCore.Hangfire;

/// <summary>
/// Extension methods for registering Hangfire-backed scheduler integrations.
/// </summary>
public static class HangfireSchedulerExtensions
{
    internal const string ProviderName = "Hangfire";

    /// <summary>
    /// Configures Hangfire as the scheduler provider for the current EventStore registration.
    /// Hangfire itself must be configured separately by the application.
    /// </summary>
    /// <param name="builder">The scheduler builder.</param>
    /// <returns>The scheduler builder for chaining.</returns>
    public static ISchedulerBuilder UsingHangfire(this ISchedulerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddSchedulerProvider(ProviderName);

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISubscription, HangfireSubscription>());

        return builder;
    }

    /// <summary>
    /// Registers a Hangfire action. Completed actions are skipped on replay for the same tenant and event ID.
    /// A retry after interruption can repeat the action, so make scheduling idempotent.
    /// The action owns all Hangfire scheduling, cancellation, and replacement semantics.
    /// Prefer the named overload for production integrations so replay identity survives type renames.
    /// </summary>
    public static IEventSchedulerBuilder<TEvent> Hangfire<TEvent>(
        this IEventSchedulerBuilder<TEvent> builder,
        Func<IEvent<TEvent>, IBackgroundJobClient, IServiceProvider, CancellationToken, ValueTask> action)
        where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddProviderAction(ProviderName, registrationName: null, action);
        return builder;
    }

    /// <summary>
    /// Registers a named Hangfire action. Completed actions are skipped on replay for the same tenant and event ID.
    /// A retry after interruption can repeat the action, so make scheduling idempotent.
    /// Use a stable name for long-lived integrations where dedupe identity must survive refactors.
    /// </summary>
    public static IEventSchedulerBuilder<TEvent> Hangfire<TEvent>(
        this IEventSchedulerBuilder<TEvent> builder,
        string name,
        Func<IEvent<TEvent>, IBackgroundJobClient, IServiceProvider, CancellationToken, ValueTask> action)
        where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddProviderAction(ProviderName, name, action);
        return builder;
    }
}
