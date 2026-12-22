using System.Runtime.CompilerServices;
using System.Text.Json;
using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace EventStoreCore;

internal sealed class EntityOutboxCapture<TDbContext>(
    EntityOutboxRegistry<TDbContext> registry,
    EventTypeRegistry eventTypes,
    TimeProvider timeProvider)
    where TDbContext : DbContext
{
    private readonly ConditionalWeakTable<DbContext, List<EntityEntry<DbOutboxMessage>>> _pending = new();

    // A later SavingChanges interceptor can throw before EF starts its failure handling.
    internal void BeginSave(DbContext dbContext) => Complete(dbContext, discard: true);

    internal void Capture(DbContext dbContext)
    {
        Track(dbContext, GetChanges(dbContext).SelectMany(CreateEvents));
    }

    internal async Task CaptureInlineAsync(
        DbContext dbContext,
        Func<IOutboxEvent, Task<bool>> dispatch,
        CancellationToken ct)
    {
        var sources = new Dictionary<object, CapturedSource>(ReferenceEqualityComparer.Instance);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var entries = GetChanges(dbContext);
            var ranHandlers = false;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                // An earlier handler in this wave may have changed or removed this source.
                if (!IsChange(entry) ||
                    (sources.TryGetValue(entry.Entity, out var previous) && previous.Matches(entry)))
                {
                    continue;
                }

                var current = new CapturedSource(entry);
                sources[entry.Entity] = current;
                foreach (var captured in CreateEvents(entry))
                {
                    // Preserve IDs and avoid re-dispatching unchanged events from a multi-event factory.
                    var existing = previous?.TakeEquivalent(captured);
                    current.Events.Add(existing ?? captured);
                    if (existing is null)
                    {
                        ranHandlers |= await dispatch(new OutboxEvent(captured.Message, captured.EventType, captured.Data));
                    }
                }
            }

            if (!ranHandlers)
            {
                // Only the last version of each still-pending source belongs in the durable outbox.
                Track(dbContext, entries.SelectMany(entry => sources[entry.Entity].Events));
                return;
            }
        }
    }

    private EntityEntry[] GetChanges(DbContext dbContext)
    {
        dbContext.ChangeTracker.DetectChanges();
        return dbContext.ChangeTracker.Entries()
            .Where(entry => IsChange(entry) && registry.Registrations.ContainsKey(entry.Metadata.ClrType))
            .ToArray();
    }

    private static bool IsChange(EntityEntry entry) =>
        entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted;

    private IEnumerable<CapturedOutboxEvent> CreateEvents(EntityEntry entry)
    {
        var registration = registry.Registrations[entry.Metadata.ClrType];
        var changeKind = ToChangeKind(entry.State);
        var events = registration.CreateEvents(entry, changeKind);

        foreach (var @event in events)
        {
            var eventType = @event.GetType();
            if (eventType.IsValueType)
            {
                throw new InvalidOperationException(
                    $"Entity outbox event type '{eventType}' must be a reference type.");
            }

            var message = new DbOutboxMessage
            {
                EventId = Guid.NewGuid(),
                TenantId = registration.GetTenantId(entry.Entity),
                Type = eventType.AssemblyQualifiedName
                    ?? throw new InvalidOperationException($"Event type '{eventType}' has no assembly-qualified name."),
                TypeName = eventTypes.ResolveName(eventType),
                Data = JsonSerializer.Serialize(@event, eventType, registry.SerializerOptions),
                Timestamp = timeProvider.GetUtcNow(),
                SourceEntityType = registration.EntityType.AssemblyQualifiedName
                    ?? registration.EntityType.FullName
                    ?? registration.EntityType.Name,
                SourceEntityKey = SerializeKey(entry, registry.SerializerOptions),
                ChangeKind = changeKind
            };

            yield return new CapturedOutboxEvent(message, eventType, @event);
        }
    }

    private void Track(DbContext dbContext, IEnumerable<CapturedOutboxEvent> events)
    {
        var pending = new List<EntityEntry<DbOutboxMessage>>();
        foreach (var captured in events)
        {
            if (pending.Count == 0)
            {
                _pending.Add(dbContext, pending);
                // EF raises the context event even when concurrency errors skip the interceptor callback.
                dbContext.SaveChangesFailed += OnSaveFailed;
            }

            var message = dbContext.Entry(captured.Message);
            pending.Add(message);
            message.State = EntityState.Added;
        }
    }

    private void OnSaveFailed(object? sender, SaveChangesFailedEventArgs args)
        => Complete(sender as DbContext, discard: true);

    internal void Complete(DbContext? dbContext, bool discard)
    {
        if (dbContext is null || !_pending.Remove(dbContext, out var pending))
        {
            return;
        }

        dbContext.SaveChangesFailed -= OnSaveFailed;
        if (discard)
        {
            foreach (var message in pending)
            {
                if (message.State == EntityState.Added)
                {
                    message.State = EntityState.Detached;
                }
            }
        }
    }

    private static string SerializeKey(EntityEntry entry, JsonSerializerOptions serializerOptions)
    {
        var primaryKey = entry.Metadata.FindPrimaryKey()
            ?? throw new InvalidOperationException(
                $"Entity type '{entry.Metadata.ClrType.FullName}' must have a primary key to emit outbox events.");

        var values = primaryKey.Properties.ToDictionary(
            property => property.Name,
            property => entry.Property(property.Name).CurrentValue);

        return JsonSerializer.Serialize(values, serializerOptions);
    }

    private static EntityChangeKind ToChangeKind(EntityState state) => state switch
    {
        EntityState.Added => EntityChangeKind.Added,
        EntityState.Modified => EntityChangeKind.Modified,
        EntityState.Deleted => EntityChangeKind.Deleted,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };

    private sealed class CapturedSource
    {
        private readonly EntityState _state;
        private readonly PropertyValues _values;

        internal CapturedSource(EntityEntry entry)
        {
            _state = entry.State;
            _values = entry.CurrentValues.Clone();
            foreach (var property in _values.Properties)
            {
                _values[property] = property.GetValueComparer().Snapshot(_values[property]);
            }
        }

        internal List<CapturedOutboxEvent> Events { get; } = [];

        internal bool Matches(EntityEntry entry) =>
            entry.State == _state && _values.Properties.All(property =>
                property.GetValueComparer().Equals(_values[property], entry.CurrentValues[property]));

        internal CapturedOutboxEvent? TakeEquivalent(CapturedOutboxEvent candidate)
        {
            var index = Events.FindIndex(item =>
                item.EventType == candidate.EventType &&
                item.Message.TenantId == candidate.Message.TenantId &&
                item.Message.ChangeKind == candidate.Message.ChangeKind &&
                item.Message.SourceEntityKey == candidate.Message.SourceEntityKey &&
                item.Message.Data == candidate.Message.Data);
            if (index < 0)
            {
                return null;
            }

            var match = Events[index];
            Events.RemoveAt(index);
            return match;
        }
    }

    private sealed record CapturedOutboxEvent(DbOutboxMessage Message, Type EventType, object Data);
}
