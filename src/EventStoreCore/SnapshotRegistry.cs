using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace EventStoreCore;

internal sealed class SnapshotRegistry
{
    private readonly IReadOnlyList<SnapshotRegistration> _registrations;
    private readonly IEventStoreSerializer _serializer;

    public SnapshotRegistry(
        IEnumerable<SnapshotRegistration> registrations,
        IEventStoreSerializer serializer)
    {
        _registrations = registrations.ToArray();
        _serializer = serializer;
        var duplicate = _registrations
            .GroupBy(r => new { r.StreamType, r.StateType })
            .FirstOrDefault(g => g.Count() > 1);

        if (duplicate is not null)
        {
            throw new InvalidOperationException(
                $"Snapshot state '{duplicate.Key.StateType.FullName ?? duplicate.Key.StateType.Name}' is already registered for stream type '{duplicate.Key.StreamType}'.");
        }
    }

    public bool HasRegistrations => _registrations.Count > 0;

    public IReadOnlyList<SnapshotRegistration> GetForStreamType(string streamType)
        => _registrations.Where(r => r.StreamType == streamType).ToArray();

    public SnapshotRegistration? GetForState(string streamType, Type stateType)
        => _registrations.FirstOrDefault(r => r.StreamType == streamType && r.StateType == stateType);

    public async Task LoadReplayTailAsync(
        DbContext db,
        DbStream stream,
        int eventCount,
        CancellationToken cancellationToken)
    {
        var previousVersion = stream.CurrentVersion;
        var replayAfter = previousVersion;
        foreach (var registration in GetForStreamType(stream.StreamType))
        {
            if (!registration.ShouldSnapshot(previousVersion, previousVersion + eventCount))
            {
                continue;
            }

            var snapshot = await db.Set<DbSnapshot>().FindAsync(
                [stream.Id, stream.StreamType, stream.TenantId, registration.StateTypeName], cancellationToken);
            SnapshotRegistration.TrackForUpdate(db, snapshot);
            var compatible = registration.GetCompatibleSnapshot(snapshot);
            replayAfter = Math.Min(replayAfter, compatible?.Version ?? 0);
        }

        if (replayAfter < previousVersion)
        {
            // Share one tracked tail across all due states. SaveSnapshot applies each state's own cutoff.
            await db.Entry(stream).Collection(s => s.Events).Query()
                .AsTracking()
                .Where(e => e.Version > replayAfter && e.Version <= previousVersion)
                .LoadAsync(cancellationToken);
        }
    }

    public void SaveSnapshots(DbContext db, DbStream stream, long previousVersion)
    {
        foreach (var registration in GetForStreamType(stream.StreamType))
        {
            if (registration.ShouldSnapshot(previousVersion, stream.CurrentVersion))
            {
                registration.SaveSnapshot(db, stream, _serializer);
            }
        }
    }

    public DbSnapshot? LoadSnapshot<TState>(
        DbContext db,
        string streamType,
        Guid streamId,
        Guid tenantId)
        where TState : IState, new()
    {
        var registration = GetForState(streamType, typeof(TState));
        if (registration is null)
        {
            return null;
        }

        var snapshot = db.Set<DbSnapshot>()
            .AsNoTracking()
            .SingleOrDefault(x => x.StreamId == streamId
                && x.StreamType == streamType
                && x.TenantId == tenantId
                && x.StateType == registration.StateTypeName);
        // A padded or case-insensitive key can match a different stream.
        // Never check that stream's schema or use its state for this read.
        return snapshot?.StreamType == streamType ? registration.GetCompatibleSnapshot(snapshot) : null;
    }
}
