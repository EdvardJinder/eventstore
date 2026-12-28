using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace EventStoreCore;

internal abstract class SnapshotRegistration
{
    protected SnapshotRegistration(
        string streamType,
        Type stateType,
        int interval,
        int schemaVersion,
        SnapshotSchemaMismatchBehavior mismatchBehavior)
    {
        StreamType = streamType;
        StateType = stateType;
        StateTypeName = stateType.FullName
            ?? throw new InvalidOperationException($"State type '{stateType.Name}' does not have a full name.");
        Interval = interval;
        SchemaVersion = schemaVersion;
        MismatchBehavior = mismatchBehavior;
    }

    public string StreamType { get; }

    public Type StateType { get; }

    public string StateTypeName { get; }

    public int Interval { get; }

    public int SchemaVersion { get; }

    public SnapshotSchemaMismatchBehavior MismatchBehavior { get; }

    public bool ShouldSnapshot(long previousVersion, long currentVersion)
        => previousVersion / Interval < currentVersion / Interval;

    public DbSnapshot? GetCompatibleSnapshot(DbSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.SchemaVersion == SchemaVersion)
        {
            return snapshot;
        }

        if (MismatchBehavior == SnapshotSchemaMismatchBehavior.Rebuild)
        {
            return null;
        }

        throw new InvalidOperationException(
            $"Snapshot schema version {snapshot.SchemaVersion} for '{StateTypeName}' does not match configured version {SchemaVersion}.");
    }

    // Find can return a detached row under either no-tracking default. Keep the
    // existing state of local (including newly added) snapshots intact.
    internal static void TrackForUpdate(DbContext db, DbSnapshot? snapshot)
    {
        if (snapshot is not null && db.Entry(snapshot).State == EntityState.Detached)
        {
            db.Attach(snapshot);
        }
    }

    public abstract void SaveSnapshot(
        DbContext db,
        DbStream stream,
        IEventStoreSerializer serializer);
}

internal sealed class SnapshotRegistration<TState> : SnapshotRegistration
    where TState : IState, new()
{
    public SnapshotRegistration(
        string streamType,
        int interval,
        int schemaVersion,
        SnapshotSchemaMismatchBehavior mismatchBehavior)
        : base(streamType, typeof(TState), interval, schemaVersion, mismatchBehavior)
    {
    }

    public override void SaveSnapshot(
        DbContext db,
        DbStream stream,
        IEventStoreSerializer serializer)
    {
        var snapshot = db.Set<DbSnapshot>().Find(
            stream.Id,
            stream.StreamType,
            stream.TenantId,
            StateTypeName);
        TrackForUpdate(db, snapshot);

        var compatible = GetCompatibleSnapshot(snapshot);
        var snapshotVersion = compatible?.Version ?? 0;
        var snapshotState = compatible is not null
            ? Deserialize(compatible, serializer)
            : default;
        var tailStream = new DbStream
        {
            Id = stream.Id,
            StreamType = stream.StreamType,
            TenantId = stream.TenantId,
            CurrentVersion = stream.CurrentVersion,
            CreatedTimestamp = stream.CreatedTimestamp,
            UpdatedTimestamp = stream.UpdatedTimestamp,
            Events = stream.Events
                .Where(e => e.Version > snapshotVersion)
                .OrderBy(e => e.Version)
                .ToList()
        };

        var replay = new DbContextStream<TState>(tailStream, db, snapshotState);
        var data = serializer.Serialize(replay.State, typeof(TState));
        if (replay.ReadUnassignedSequence)
        {
            // Generated sequences are unavailable until SaveChanges. Keep the
            // confirmed prefix and let typed reads replay the pending batch
            // with its real sequence numbers. Never guess a database sequence.
            tailStream.Events = tailStream.Events.TakeWhile(e => e.Sequence > 0).ToList();
            if (tailStream.Events.Count == 0)
            {
                return;
            }

            tailStream.CurrentVersion = tailStream.Events.Last().Version;
            var committed = new DbContextStream<TState>(tailStream, db, snapshotState);
            data = serializer.Serialize(committed.State, typeof(TState));
        }

        if (snapshot is null)
        {
            snapshot = new DbSnapshot
            {
                StreamId = stream.Id,
                StreamType = stream.StreamType,
                TenantId = stream.TenantId,
                StateType = StateTypeName
            };
            db.Add(snapshot);
        }

        snapshot.Version = tailStream.CurrentVersion;
        snapshot.Data = data;
        snapshot.SchemaVersion = SchemaVersion;
        snapshot.Timestamp = DateTimeOffset.UtcNow;
    }

    internal static TState? Deserialize(
        DbSnapshot snapshot,
        IEventStoreSerializer serializer)
        => (TState?)serializer.Deserialize(snapshot.Data, typeof(TState));
}
