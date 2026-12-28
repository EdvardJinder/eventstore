using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace EventStoreCore;

// Preserve application changes while an EventStore operation saves its own rows.
internal sealed record PendingEntry(
    object Entity,
    EntityState State,
    PropertyValues CurrentValues,
    PropertyValues OriginalValues)
{
    internal static IReadOnlyList<PendingEntry> Capture(DbContext db) =>
        db.ChangeTracker.Entries()
            .Where(entry => IsPending(entry.State))
            .Select(entry => new PendingEntry(
                entry.Entity,
                entry.State,
                entry.CurrentValues.Clone(),
                entry.OriginalValues.Clone()))
            .ToArray();

    internal static void Suppress(DbContext db, IEnumerable<PendingEntry> entries)
    {
        foreach (var entry in entries)
        {
            db.Entry(entry.Entity).State = entry.State == EntityState.Added
                ? EntityState.Detached
                : EntityState.Unchanged;
        }
    }

    internal static void Restore(DbContext db, IEnumerable<PendingEntry> entries)
    {
        foreach (var entry in entries)
        {
            var trackedEntry = db.Entry(entry.Entity);
            if (entry.State != EntityState.Added)
            {
                trackedEntry.CurrentValues.SetValues(entry.CurrentValues);
                trackedEntry.OriginalValues.SetValues(entry.OriginalValues);
            }
            trackedEntry.State = entry.State;
        }
    }

    internal static bool IsPending(EntityState state) =>
        state is EntityState.Added or EntityState.Modified or EntityState.Deleted;
}
