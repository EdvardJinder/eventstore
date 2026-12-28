using Microsoft.EntityFrameworkCore;

namespace EventStoreCore;

internal static class ProjectionSnapshots
{
    internal static async ValueTask<T?> FindAsync<T>(DbContext db, object key, CancellationToken ct)
        where T : class
    {
        var set = db.Set<T>();
        if (db.ChangeTracker.QueryTrackingBehavior == QueryTrackingBehavior.TrackAll)
        {
            return await set.FindAsync([key], ct);
        }

        // FindAsync honors the context's tracking default. A detached result would look like
        // a new snapshot. Prefer pending changes, then load the existing view with tracking.
        var local = set.Local.FindEntryUntyped([key]);
        if (local != null) return local.Entity;

        var property = set.EntityType.FindPrimaryKey()!.Properties.Single().Name;
        return await set.AsTracking().SingleOrDefaultAsync(
            entity => EF.Property<object>(entity, property).Equals(key), ct);
    }
}
