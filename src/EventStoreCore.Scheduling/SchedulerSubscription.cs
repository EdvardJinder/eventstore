using EventStoreCore.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EventStoreCore.Scheduling;

internal abstract class SchedulerSubscription(
    string providerName,
    IServiceScopeFactory scopeFactory,
    ISchedulerEventApplicationStore applicationStore,
    IOptions<SchedulerOptions> options) : ISubscription
{
    private readonly IReadOnlyList<IEventSchedulerRegistration> _registrations = options.Value.Registrations;

    public Task Handle(IEvent @event, CancellationToken ct) => TryHandleAsync(@event, ct);

    // Only the daemon owns a checkpoint. Direct calls retain their replay-safe no-op for a busy claim.
    internal async Task<bool> TryHandleAsync(IEvent @event, CancellationToken ct)
    {
        foreach (var registration in _registrations)
        {
            if (registration.EventType != @event.EventType || registration.ProviderName != providerName)
            {
                continue;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            if (!await registration.TryApplyAsync(@event, scope.ServiceProvider, applicationStore, ct))
            {
                return false;
            }
        }

        return true;
    }
}
