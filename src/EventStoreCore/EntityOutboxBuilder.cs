using System.Text.Json;
using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;

namespace EventStoreCore;

internal sealed class EntityOutboxBuilder<TDbContext> : IEntityOutboxBuilder
    where TDbContext : DbContext
{
    private readonly IServiceCollection _services;
    private readonly HashSet<Type> _configuredHere = [];
    private readonly Dictionary<Type, IEntityOutboxRegistration> _registrations = [];
    private readonly Dictionary<string, LegacyOutboxSchema> _legacySchemas = new(StringComparer.OrdinalIgnoreCase);

    internal EntityOutboxBuilder(
        IServiceCollection services,
        EntityOutboxRegistry<TDbContext>? previous)
    {
        _services = services;
        if (previous is not null)
        {
            _registrations = new(previous.Registrations);
            _legacySchemas = new(previous.LegacySchemas, StringComparer.OrdinalIgnoreCase);
            SerializerOptions = new(previous.SerializerOptions);
        }
    }

    public JsonSerializerOptions SerializerOptions { get; } = new();

    public IEntityOutboxEntityBuilder<TEntity> For<TEntity>()
        where TEntity : class
    {
        if (_registrations.TryGetValue(typeof(TEntity), out var existing))
        {
            if (!_configuredHere.Contains(typeof(TEntity)))
            {
                throw new InvalidOperationException(
                    $"Entity '{typeof(TEntity)}' is already configured for outbox context '{typeof(TDbContext)}'. " +
                    "Configure all rules for this entity in the same AddEntityOutbox call.");
            }

            return (EntityOutboxEntityBuilder<TEntity>)existing;
        }

        var registration = new EntityOutboxEntityBuilder<TEntity>();
        _registrations.Add(typeof(TEntity), registration);
        _configuredHere.Add(typeof(TEntity));
        return registration;
    }

    public IEntityOutboxBuilder AddEvent<TEvent>()
        where TEvent : class
        => AddEvent<TEvent>(EventTypeNameHelper.ToSnakeCase(typeof(TEvent)), null);

    public IEntityOutboxBuilder AddEvent<TEvent>(string eventTypeName)
        where TEvent : class
        => AddEvent<TEvent>(eventTypeName, null);

    public IEntityOutboxBuilder AddEvent<TEvent>(
        string eventTypeName,
        Action<IEventTypeBuilder<TEvent>>? configure)
        where TEvent : class
    {
        if (string.IsNullOrWhiteSpace(eventTypeName))
        {
            throw new ArgumentException("Event type name cannot be empty.", nameof(eventTypeName));
        }

        _services.AddSingleton(new EventTypeRegistration(typeof(TEvent), eventTypeName.Trim(), SchemaVersion: null));
        configure?.Invoke(new EventTypeBuilder<TEvent>(_services));
        return this;
    }

    public IEntityOutboxBuilder UseLegacySchema(string eventTypeName, long throughSequence, int schemaVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventTypeName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(throughSequence);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaVersion);

        var name = eventTypeName.Trim();
        var rule = new LegacyOutboxSchema(throughSequence, schemaVersion);
        if (_legacySchemas.TryGetValue(name, out var previous) && previous != rule)
        {
            throw new InvalidOperationException(
                $"A different legacy schema is already configured for '{name}' in outbox context '{typeof(TDbContext)}'.");
        }

        _legacySchemas[name] = rule;
        return this;
    }

    internal EntityOutboxRegistry<TDbContext> Build()
    {
        return new EntityOutboxRegistry<TDbContext>(_registrations, SerializerOptions, _legacySchemas);
    }
}

internal interface IEntityOutboxRegistration
{
    Type EntityType { get; }

    IReadOnlyList<object> CreateEvents(EntityEntry entry, EntityChangeKind changeKind);

    Guid GetTenantId(object entity);
}

internal sealed class EntityOutboxEntityBuilder<TEntity> :
    IEntityOutboxEntityBuilder<TEntity>,
    IEntityOutboxChangeBuilder<TEntity>,
    IEntityOutboxRegistration
    where TEntity : class
{
    private readonly Dictionary<EntityChangeKind, List<Func<EntityChange<TEntity>, IReadOnlyCollection<object>>>> _factories = [];
    private Func<TEntity, Guid> _tenantSelector = _ => Guid.Empty;

    public Type EntityType => typeof(TEntity);

    public IEntityOutboxEntityBuilder<TEntity> On(Action<IEntityOutboxChangeBuilder<TEntity>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(this);
        return this;
    }

    public IEntityOutboxEntityBuilder<TEntity> TenantId(Func<TEntity, Guid> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        _tenantSelector = selector;
        return this;
    }

    public IEntityOutboxChangeBuilder<TEntity> Added(Func<EntityChange<TEntity>, object?> factory)
        => AddSingle(EntityChangeKind.Added, factory);

    public IEntityOutboxChangeBuilder<TEntity> Added(
        Func<EntityChange<TEntity>, IReadOnlyCollection<object>> factory)
        => AddMany(EntityChangeKind.Added, factory);

    public IEntityOutboxChangeBuilder<TEntity> Modified(Func<EntityChange<TEntity>, object?> factory)
        => AddSingle(EntityChangeKind.Modified, factory);

    public IEntityOutboxChangeBuilder<TEntity> Modified(
        Func<EntityChange<TEntity>, IReadOnlyCollection<object>> factory)
        => AddMany(EntityChangeKind.Modified, factory);

    public IEntityOutboxChangeBuilder<TEntity> Deleted(Func<EntityChange<TEntity>, object?> factory)
        => AddSingle(EntityChangeKind.Deleted, factory);

    public IEntityOutboxChangeBuilder<TEntity> Deleted(
        Func<EntityChange<TEntity>, IReadOnlyCollection<object>> factory)
        => AddMany(EntityChangeKind.Deleted, factory);

    public IReadOnlyList<object> CreateEvents(EntityEntry entry, EntityChangeKind changeKind)
    {
        if (!_factories.TryGetValue(changeKind, out var factories))
        {
            return [];
        }

        var typedEntry = entry.Context.Entry((TEntity)entry.Entity);
        var change = new EntityChange<TEntity>(typedEntry);
        var events = factories
            .SelectMany(factory => factory(change)
                ?? throw new InvalidOperationException("An entity outbox event factory returned null. Return an empty collection instead."))
            .ToArray();

        if (events.Any(@event => @event is null))
        {
            throw new InvalidOperationException("An entity outbox event factory returned an array containing null.");
        }

        return events;
    }

    public Guid GetTenantId(object entity) => _tenantSelector((TEntity)entity);

    private IEntityOutboxChangeBuilder<TEntity> AddSingle(
        EntityChangeKind changeKind,
        Func<EntityChange<TEntity>, object?> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return AddMany(changeKind, change =>
        {
            var @event = factory(change);
            return @event is null ? [] : [@event];
        });
    }

    private IEntityOutboxChangeBuilder<TEntity> AddMany(
        EntityChangeKind changeKind,
        Func<EntityChange<TEntity>, IReadOnlyCollection<object>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        if (!_factories.TryGetValue(changeKind, out var factories))
        {
            factories = [];
            _factories.Add(changeKind, factories);
        }

        factories.Add(factory);
        return this;
    }
}

internal sealed record LegacyOutboxSchema(long ThroughSequence, int SchemaVersion);

internal sealed class EntityOutboxRegistry<TDbContext>(
    IReadOnlyDictionary<Type, IEntityOutboxRegistration> registrations,
    JsonSerializerOptions serializerOptions,
    IReadOnlyDictionary<string, LegacyOutboxSchema> legacySchemas)
    where TDbContext : DbContext
{
    internal IReadOnlyDictionary<Type, IEntityOutboxRegistration> Registrations { get; } = registrations;

    internal IReadOnlyDictionary<string, LegacyOutboxSchema> LegacySchemas { get; } = legacySchemas;

    // Defer validation until the shared event registry includes every module, in either registration order.
    internal IReadOnlyDictionary<string, LegacyOutboxSchema> GetValidatedLegacySchemas(EventTypeRegistry eventTypes)
    {
        foreach (var (name, rule) in LegacySchemas)
        {
            if (!eventTypes.TryGetType(name, out var eventType) ||
                rule.SchemaVersion >= eventTypes.ResolveSchemaVersion(eventType))
            {
                throw new InvalidOperationException(
                    $"Legacy outbox schema {rule.SchemaVersion} for '{name}' in '{typeof(TDbContext)}' requires " +
                    "a canonical event name with a newer version registered in AddEventStore.");
            }
        }

        return LegacySchemas;
    }

    internal JsonSerializerOptions SerializerOptions { get; } = serializerOptions;

    internal IEventStoreSerializer Serializer { get; } =
        new SystemTextJsonEventStoreSerializer(serializerOptions);
}
