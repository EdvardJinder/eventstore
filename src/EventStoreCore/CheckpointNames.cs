using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EventStoreCore;

internal static class CheckpointNames
{
    // Providers with padded string equality map this additional key component.
    internal const string LengthProperty = nameof(DbSubscription.NameLength);

    internal static string NameProperty<TEntity>()
    {
        if (typeof(TEntity) == typeof(DbSubscription))
            return nameof(DbSubscription.SubscriptionAssemblyQualifiedName);
        if (typeof(TEntity) == typeof(DbOutboxSubscription))
            return nameof(DbOutboxSubscription.SubscriptionAssemblyQualifiedName);
        if (typeof(TEntity) == typeof(DbProjectionStatus))
            return nameof(DbProjectionStatus.ProjectionName);

        throw new InvalidOperationException($"{typeof(TEntity).Name} is not a consumer checkpoint.");
    }

    internal static IQueryable<TEntity> WithName<TEntity>(this DbSet<TEntity> rows, string name)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(name);
        var property = NameProperty<TEntity>();
        var query = rows.Where(row => EF.Property<string>(row, property) == name);
        if (rows.EntityType.FindProperty(LengthProperty) is null)
        {
            return query;
        }

        ValidateLength(rows, name);
        var length = name.Length;
        return query.Where(row => EF.Property<int>(row, LengthProperty) == length);
    }

    internal static async Task<TEntity?> LoadForUpdateAsync<TEntity>(
        this DbSet<TEntity> rows, string name, CheckpointScopeKey scope, CancellationToken ct)
        where TEntity : class
    {
        // A tracking query reuses stale values after a different scope changes the checkpoint.
        // Look up only this key, including the length component on providers with padded keys.
        object[] key = rows.EntityType.FindProperty(LengthProperty) is null
            ? [name, scope.Scope, scope.TenantId]
            : [name, scope.Scope, scope.TenantId, name.Length];
        var tracked = rows.Local.FindEntryUntyped(key);
        if (tracked is null)
        {
            return await rows.WithName(name).AsTracking().FirstOrDefaultAsync(row =>
                EF.Property<CheckpointScope>(row, nameof(DbSubscription.CheckpointScope)) == scope.Scope &&
                EF.Property<Guid>(row, nameof(DbSubscription.TenantId)) == scope.TenantId, ct);
        }

        if (tracked.State != EntityState.Unchanged)
        {
            throw new InvalidOperationException("Save pending changes to this checkpoint before managing it.");
        }

        await tracked.ReloadAsync(ct);
        return tracked.State == EntityState.Detached ? null : tracked.Entity;
    }

    internal static async Task ValidateAsync<TContext, TEntity>(IServiceProvider provider, IEnumerable<string> names)
        where TContext : DbContext
        where TEntity : class
    {
        var longest = names.MaxBy(name => name.Length);
        if (longest is null)
        {
            return;
        }

        await using var scope = provider.CreateAsyncScope();
        var rows = scope.ServiceProvider.GetRequiredService<TContext>().Set<TEntity>();
        if (rows.EntityType.FindProperty(LengthProperty) is not null)
        {
            ValidateLength(rows, longest);
        }
    }

    private static void ValidateLength<TEntity>(DbSet<TEntity> rows, string name) where TEntity : class
    {
        if (rows.EntityType.GetProperty(NameProperty<TEntity>()).GetMaxLength() is int limit && name.Length > limit)
        {
            throw new ArgumentOutOfRangeException(nameof(name), name.Length,
                $"{typeof(TEntity).Name} checkpoint names cannot exceed {limit} UTF-16 code units.");
        }
    }
}
