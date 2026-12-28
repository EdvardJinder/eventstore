using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace EventStoreCore;

// Preserve application changes while an EventStore operation saves its own rows.
internal sealed record PendingEntry(
    EntityEntry TrackedEntry,
    EntityState State,
    PropertyValues CurrentValues,
    PropertyValues OriginalValues,
    string[] ModifiedProperties)
{
    internal object Entity => TrackedEntry.Entity;

    internal static IReadOnlyList<PendingEntry> Capture(DbContext db, object? except = null)
    {
        // Outbox capture detects changes during SaveChanges even if the caller
        // disabled automatic detection. Protect those edits before saving.
        if (!db.ChangeTracker.AutoDetectChangesEnabled)
        {
            db.ChangeTracker.DetectChanges();
        }

        return db.ChangeTracker.Entries()
            .Where(entry => IsPending(entry.State) && !ReferenceEquals(entry.Entity, except))
            .Select(entry => new PendingEntry(
                entry,
                entry.State,
                entry.CurrentValues.Clone(),
                entry.OriginalValues.Clone(),
                entry.State == EntityState.Modified
                    ? entry.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToArray()
                    : []))
            .ToArray();
    }

    internal static void Suppress(IEnumerable<PendingEntry> entries)
    {
        foreach (var entry in entries)
        {
            entry.TrackedEntry.State = entry.State == EntityState.Added
                ? EntityState.Detached
                : EntityState.Unchanged;
        }
    }

    internal static void Restore(IEnumerable<PendingEntry> entries)
    {
        foreach (var entry in entries)
        {
            // Reattach the same entry so references held by the caller stay valid.
            var trackedEntry = entry.TrackedEntry;
            if (entry.State == EntityState.Added)
            {
                trackedEntry.State = EntityState.Added;
                continue;
            }

            trackedEntry.CurrentValues.SetValues(entry.CurrentValues);
            trackedEntry.OriginalValues.SetValues(entry.OriginalValues);
            if (entry.State == EntityState.Modified)
            {
                foreach (var name in entry.ModifiedProperties)
                {
                    trackedEntry.Property(name).IsModified = true;
                }
            }
            else
            {
                trackedEntry.State = entry.State;
            }
        }
    }

    internal static bool IsPending(EntityState state) =>
        state is EntityState.Added or EntityState.Modified or EntityState.Deleted;
}
