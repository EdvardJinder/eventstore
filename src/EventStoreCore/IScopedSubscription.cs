using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace EventStoreCore;


/// <summary>
/// A subscription that prefers to run with an existing DbContext/transaction scope.
/// </summary>
public interface IScopedSubscription : ISubscription
{
    /// <summary>
    /// Processes an event using the original 1.0 subscription contract.
    /// Implementations that only need the event may use the default handler.
    /// </summary>
    Task HandleAsync(DbContext dbContext, IEvent @event, CancellationToken ct) =>
        Handle(@event, ct);

    /// <summary>
    /// Processes an event using the provided DbContext scope.
    /// </summary>
    /// <param name="dbContext">The DbContext scope for persistence.</param>
    /// <param name="services">The application service provider for the active scope.</param>
    /// <param name="event">The event to handle.</param>
    /// <param name="ct">Cancellation token.</param>
    Task HandleAsync(DbContext dbContext, IServiceProvider services, IEvent @event, CancellationToken ct) =>
        HandleAsync(dbContext, @event, ct);
}

