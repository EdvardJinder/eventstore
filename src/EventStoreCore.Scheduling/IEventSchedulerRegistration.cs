using EventStoreCore.Abstractions;

namespace EventStoreCore.Scheduling;

internal interface IEventSchedulerRegistration
{
    string ProviderName { get; }

    string RegistrationName { get; }

    Type EventType { get; }

    // False leaves this event pending until the next daemon poll.
    Task<bool> TryApplyAsync(
        IEvent @event,
        IServiceProvider serviceProvider,
        ISchedulerEventApplicationStore applicationStore,
        CancellationToken ct);
}
