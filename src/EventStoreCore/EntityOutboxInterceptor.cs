using System.Runtime.CompilerServices;
using System.Text.Json;
using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EventStoreCore;

internal sealed class EntityOutboxInterceptor<TDbContext>(
    EntityOutboxRegistry<TDbContext> registry,
    EventTypeRegistry eventTypes,
    SequenceCommitOrderInterceptor commitOrder,
    TimeProvider timeProvider) : SaveChangesInterceptor
    where TDbContext : DbContext
{
    private readonly ConditionalWeakTable<DbContext, List<EntityEntry<DbOutboxMessage>>> _pending = new();

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        Capture(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Capture(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Complete(eventData.Context, discard: false);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        Complete(eventData.Context, discard: false);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesCanceled(DbContextEventData eventData)
        => Complete(eventData.Context, discard: true);

    public override Task SaveChangesCanceledAsync(
        DbContextEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Complete(eventData.Context, discard: true);
        return Task.CompletedTask;
    }

    private void Capture(DbContext? dbContext)
    {
        if (dbContext is null)
        {
            return;
        }

        // A later SavingChanges interceptor can throw before EF starts its failure handling.
        Complete(dbContext, discard: true);
        try
        {
            CaptureEntries(dbContext);
        }
        catch
        {
            // SavingChanges runs outside EF's try/catch. ExistingDbContext may already
            // have started commit ordering before the outbox factory ran.
            Complete(dbContext, discard: true);
            commitOrder.EndSave(dbContext);
            throw;
        }
    }

    private void CaptureEntries(DbContext dbContext)
    {
        dbContext.ChangeTracker.DetectChanges();
        var entries = dbContext.ChangeTracker.Entries()
            .Where(entry =>
                entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted &&
                registry.Registrations.ContainsKey(entry.Metadata.ClrType))
            .ToArray();

        if (entries.Length == 0)
        {
            return;
        }

        var pending = new List<EntityEntry<DbOutboxMessage>>();
        _pending.Add(dbContext, pending);
        // EF raises the context event even for concurrency failures that skip the interceptor callback.
        dbContext.SaveChangesFailed += OnSaveFailed;

        foreach (var entry in entries)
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

                var message = dbContext.Entry(new DbOutboxMessage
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
                });
                pending.Add(message);
                message.State = EntityState.Added;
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

    private void OnSaveFailed(object? sender, SaveChangesFailedEventArgs args)
        => Complete(sender as DbContext, discard: true);

    private void Complete(DbContext? dbContext, bool discard)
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
}
