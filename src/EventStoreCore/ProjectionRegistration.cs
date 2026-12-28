using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EventStoreCore;


/// <summary>
/// Internal registration information for a projection.
/// </summary>
internal sealed class ProjectionRegistration
{
    /// <summary>
    /// The unique name of the projection (typically the fully qualified type name).
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The configured execution mode.
    /// </summary>
    public required ProjectionMode Mode { get; init; }

    /// <summary>
    /// The version of the projection from the attribute or options.
    /// </summary>
    public required int Version { get; init; }

    /// <summary>
    /// The projection type.
    /// </summary>
    public required Type ProjectionType { get; init; }

    /// <summary>
    /// The snapshot entity type.
    /// </summary>
    public required Type SnapshotType { get; init; }

    /// <summary>
    /// The configured projection options.
    /// </summary>
    public required ProjectionOptions Options { get; init; }

    /// <summary>
    /// Action to clear all projection data via IProjection.ClearAsync.
    /// </summary>
    public required Func<DbContext, IServiceProvider, CancellationToken, Task> ClearAction { get; init; }

    /// <summary>
    /// Action to evolve a snapshot with an event via IProjection.Evolve.
    /// </summary>
    public required Func<DbContext, IServiceProvider, object, IEvent, CancellationToken, Task> EvolveAction { get; init; }

    /// <summary>
    /// Function to find or create a snapshot by key.
    /// </summary>
    public required Func<DbContext, object, CancellationToken, Task<object>> GetOrCreateSnapshotAction { get; init; }

    /// <summary>
    /// Action to add a new snapshot to the context.
    /// </summary>
    public required Action<DbContext, object> AddSnapshotAction { get; init; }

    // Normal processing and skip recovery must use the same conversion, filtering and snapshot rules.
    internal async Task ApplyEventsAsync(
        DbContext dbContext,
        IServiceProvider services,
        DbProjectionStatus status,
        IReadOnlyList<DbEvent> events,
        ILogger logger,
        CancellationToken ct)
    {
        var registry = services.GetService<EventTypeRegistry>();
        var serializer = services.GetService<IEventStoreSerializer>() ?? new SystemTextJsonEventStoreSerializer();
        foreach (var dbEvent in events)
        {
            var @event = dbEvent.ToEvent(registry, serializer, Options.ShouldIgnoreUnknown);
            if (@event is null)
            {
                logger.LogDebug(
                    "Skipping unresolvable event type {TypeName} at sequence {Sequence} for projection {Projection}",
                    dbEvent.TypeName, dbEvent.Sequence, Name);
            }
            else if (Options.IsHandled(@event.EventType))
            {
                var keySelector = Options.GetKeySelector(@event.EventType);
                var key = keySelector((IEvent<object>)@event);
                var snapshot = await GetOrCreateSnapshotAction(dbContext, key, ct);
                var isNew = dbContext.Entry(snapshot).State == EntityState.Detached;
                await EvolveAction(dbContext, services, snapshot, @event, ct);
                if (isNew)
                {
                    AddSnapshotAction(dbContext, snapshot);
                }
            }

            status.Position = dbEvent.Sequence;
        }
    }
}
