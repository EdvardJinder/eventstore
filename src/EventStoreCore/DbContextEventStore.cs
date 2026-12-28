using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace EventStoreCore;

/// <summary>
/// EF Core-backed implementation of <see cref="IEventStore" />.
/// </summary>
/// <param name="db">The DbContext used for persistence.</param>
public sealed class DbContextEventStore(DbContext db) : IEventStore
{
    private readonly SnapshotRegistry? _snapshots = ResolveSnapshotRegistry(db);
    private readonly EventTypeRegistry? _eventTypes = ResolveService<EventTypeRegistry>(db);
    private readonly IEventStoreSerializer _serializer =
        ResolveService<IEventStoreSerializer>(db) ?? new SystemTextJsonEventStoreSerializer();

    /// <inheritdoc />
    public Task<AppendResult> AppendAsync(
        AppendOperation operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(operation.StreamType);

        return AppendCoreAsync(
            operation.StreamType,
            operation.StreamId,
            operation.TenantId,
            operation.ExpectedVersion,
            operation.Events,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StreamPage?> ReadPageAsync(
        string streamType,
        Guid streamId,
        Guid tenantId,
        StreamReadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamType);
        ArgumentNullException.ThrowIfNull(options);
        ValidateReadOptions(options);

        var capturedVersion = await db.MatchingStreams(streamType, streamId, tenantId)
            .AsNoTracking()
            .Select(x => (long?)x.CurrentVersion)
            .SingleOrDefaultAsync(cancellationToken);
        if (!capturedVersion.HasValue)
        {
            return null;
        }

        var fromVersion = options.FromVersion
            ?? (options.Direction == StreamReadDirection.Forward ? 1 : capturedVersion.Value);
        var toVersion = options.ToVersion
            ?? (options.Direction == StreamReadDirection.Forward ? capturedVersion.Value : 1);
        var empty = fromVersion < 1
            || toVersion < 1
            || (options.Direction == StreamReadDirection.Forward
                ? fromVersion > toVersion
                : fromVersion < toVersion);
        if (empty)
        {
            return new StreamPage([], capturedVersion.Value, null);
        }

        IQueryable<DbEvent> query = db.Set<DbEvent>()
            .AsNoTracking()
            .Where(x => x.StreamId == streamId
                && x.StreamType == streamType
                && x.TenantId == tenantId
                && x.Version <= capturedVersion.Value);
        query = options.Direction == StreamReadDirection.Forward
            ? query
                .Where(x => x.Version >= fromVersion && x.Version <= toVersion)
                .OrderBy(x => x.Version)
            : query
                .Where(x => x.Version <= fromVersion && x.Version >= toVersion)
                .OrderByDescending(x => x.Version);

        var records = await query.Take(options.MaxCount + 1).ToListAsync(cancellationToken);
        var hasMore = records.Count > options.MaxCount;
        if (hasMore)
        {
            records.RemoveAt(records.Count - 1);
        }

        var events = records.Select(x => x.ToEvent(_eventTypes, _serializer)).ToArray();
        var nextVersion = hasMore && records.Count > 0
            ? records[^1].Version + (options.Direction == StreamReadDirection.Forward ? 1 : -1)
            : (long?)null;
        return new StreamPage(events, capturedVersion.Value, nextVersion);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<IEvent> ReadAsync(
        string streamType,
        Guid streamId,
        Guid tenantId,
        StreamReadOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateReadOptions(options);
        var pageOptions = new StreamReadOptions
        {
            Direction = options.Direction,
            FromVersion = options.FromVersion,
            ToVersion = options.ToVersion,
            MaxCount = options.MaxCount
        };
        long? capturedVersion = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await ReadPageAsync(
                streamType,
                streamId,
                tenantId,
                pageOptions,
                cancellationToken);
            if (page is null)
            {
                yield break;
            }

            capturedVersion ??= page.StreamVersion;
            foreach (var @event in page.Events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return @event;
            }

            if (!page.NextVersion.HasValue)
            {
                yield break;
            }

            pageOptions.FromVersion = page.NextVersion;
            if (options.Direction == StreamReadDirection.Forward)
            {
                pageOptions.ToVersion = Math.Min(
                    options.ToVersion ?? capturedVersion.Value,
                    capturedVersion.Value);
            }
        }
    }

    private static void ValidateReadOptions(StreamReadOptions options)
    {
        if (options.MaxCount <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxCount,
                "Page size must be greater than zero.");
        }

        if (!Enum.IsDefined(options.Direction))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.Direction,
                "Read direction is not supported.");
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyStream> AppendAsync(
        Guid streamId,
        ExpectedVersion expectedVersion,
        IEnumerable<object> events,
        CancellationToken cancellationToken = default)
        => AppendAsync(string.Empty, streamId, Guid.Empty, expectedVersion, events, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream> AppendAsync(
        Guid streamId,
        Guid tenantId,
        ExpectedVersion expectedVersion,
        IEnumerable<object> events,
        CancellationToken cancellationToken = default)
        => AppendAsync(string.Empty, streamId, tenantId, expectedVersion, events, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream> AppendAsync(
        string streamType,
        Guid streamId,
        ExpectedVersion expectedVersion,
        IEnumerable<object> events,
        CancellationToken cancellationToken = default)
        => AppendAsync(streamType, streamId, Guid.Empty, expectedVersion, events, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyStream> AppendAsync(
        string streamType,
        Guid streamId,
        Guid tenantId,
        ExpectedVersion expectedVersion,
        IEnumerable<object> events,
        CancellationToken cancellationToken = default)
    {
        await AppendCoreAsync(
            streamType,
            streamId,
            tenantId,
            expectedVersion,
            events,
            cancellationToken);

        var committedStream = await db.MatchingStreams(streamType, streamId, tenantId)
            .AsNoTracking()
            .Include(x => x.Events)
            .SingleAsync(cancellationToken);

        return new DbContextStream(committedStream, db);
    }

    private async Task<AppendResult> AppendCoreAsync(
        string streamType,
        Guid streamId,
        Guid tenantId,
        ExpectedVersion expectedVersion,
        IEnumerable<object> events,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(streamType);
        ArgumentNullException.ThrowIfNull(events);

        var eventList = events.ToArray();
        ValidateEventPayloads(eventList, nameof(events));
        var hasCallerEventIds = eventList
            .OfType<EventToAppend>()
            .Any(append => append.EventId.HasValue);
        var preparedEvents = hasCallerEventIds ? PrepareEvents(eventList) : [];
        var suppliedIds = hasCallerEventIds ? ValidateEventIds(preparedEvents) : [];

        var pendingChanges = PendingEntry.Capture(db);
        ValidateNoPendingTargetChanges(
            pendingChanges,
            streamType,
            streamId,
            tenantId);

        Task<AppendResult?> ResolveRetryAsync(Exception? conflict = null) =>
            TryResolveEventIdRetryAsync(
                streamType, streamId, tenantId, expectedVersion, preparedEvents, suppliedIds, cancellationToken, conflict);

        var eventRetry = await ResolveRetryAsync();
        if (eventRetry is not null)
        {
            return eventRetry;
        }

        // A writer may have committed between the ID lookup and the stream read.
        // Check the global ID index in the same query as the version, without scanning the stream.
        var header = await db.Set<DbStream>()
            .AsTracking()
            .Where(s => s.TenantId == tenantId && s.StreamType == streamType && s.Id == streamId)
            .Select(s => new
            {
                Stream = s,
                s.CurrentVersion,
                s.UpdatedTimestamp,
                HasOverlap = suppliedIds.Length > 0 && db.Set<DbEvent>().Any(e => suppliedIds.Contains(e.EventId))
            })
            .FirstOrDefaultAsync(cancellationToken);

        // Use the database key above to detect a collision even on existing
        // schemas with case-insensitive or space-padded string comparison.
        if (header is not null && header.Stream.StreamType != streamType)
        {
            throw new InvalidOperationException(
                $"Requested stream type '{streamType}' conflicts with stored stream type '{header.Stream.StreamType}' " +
                $"for stream '{streamId}' and tenant '{tenantId}' under the database comparison rules.");
        }

        if (header?.HasOverlap == true)
        {
            eventRetry = await ResolveRetryAsync();
            if (eventRetry is not null)
            {
                return eventRetry;
            }
        }

        var stream = header is null
            ? null
            : RefreshVersion(header.Stream, header.CurrentVersion, header.UpdatedTimestamp);
        stream = expectedVersion.Mode switch
        {
            ExpectedVersionMode.Any => stream ?? CreateStream(streamType, streamId, tenantId),
            ExpectedVersionMode.NoStream when stream is null => CreateStream(streamType, streamId, tenantId),
            ExpectedVersionMode.NoStream => throw CreateConcurrencyException(
                streamType,
                streamId,
                tenantId,
                expectedVersion,
                stream!.CurrentVersion,
                "Append expected no stream, but the stream already exists."),
            ExpectedVersionMode.StreamExists when stream is not null => stream,
            ExpectedVersionMode.StreamExists => throw CreateConcurrencyException(
                streamType,
                streamId,
                tenantId,
                expectedVersion,
                actualVersion: null,
                "Append expected an existing stream, but the stream was not found."),
            ExpectedVersionMode.Exact when stream is not null && stream.CurrentVersion == expectedVersion.Version => stream,
            ExpectedVersionMode.Exact => throw CreateConcurrencyException(
                streamType,
                streamId,
                tenantId,
                expectedVersion,
                stream?.CurrentVersion,
                $"Append expected stream version {expectedVersion.Version}, but observed {(stream is null ? "no stream" : stream.CurrentVersion.ToString())}."),
            _ => throw new InvalidOperationException($"Unsupported expected-version mode: {expectedVersion.Mode}")
        };

        if (stream.CurrentVersion > 0 && _snapshots?.HasRegistrations == true)
        {
            await _snapshots.LoadReplayTailAsync(db, stream, eventList.Length, cancellationToken);
        }

        var previousVersion = stream.CurrentVersion;
        try
        {
            PendingEntry.Suppress(pendingChanges);
            new DbContextStream(stream, db).Append(eventList);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception failure)
        {
            // Serialization and snapshot construction can fail before EF detects
            // any changes. Conversely, SavedChanges callbacks can throw after EF
            // has accepted the write. Leave committed data and callback edits alone.
            db.ChangeTracker.DetectChanges();
            if (db.Entry(stream).State == EntityState.Unchanged)
            {
                throw;
            }

            DiscardFailedAppend(pendingChanges);
            if (failure is not DbUpdateException ex || !IsUniqueConstraintViolation(ex)
                || (!hasCallerEventIds && !IncludesEventStoreWrite(ex)))
            {
                throw;
            }

            // An inline row keyed by event ID can collide before EF writes the stream.
            // Recheck the entire committed batch even when EF reports only that row.
            eventRetry = await ResolveRetryAsync(ex);
            if (eventRetry is not null)
            {
                return eventRetry;
            }

            if (!IncludesEventStoreWrite(ex))
            {
                throw;
            }

            // EF can report a whole batch for a single failed inline insert. Without
            // a competing stream write, preserve the original constraint error.
            var actualVersion = await GetActualVersionAsync(streamType, streamId, tenantId, cancellationToken);
            long? observedVersion = header is null ? null : previousVersion;
            if (actualVersion == observedVersion)
            {
                throw;
            }

            throw CreateConcurrencyException(
                streamType,
                streamId,
                tenantId,
                expectedVersion,
                actualVersion,
                "Append failed because another writer modified the stream concurrently.",
                ex);
        }
        finally
        {
            PendingEntry.Restore(pendingChanges);
        }

        return CreateResult(
            streamType,
            streamId,
            tenantId,
            previousVersion,
            stream.CurrentVersion,
            stream.Events
                .Where(@event => @event.Version > previousVersion)
                .OrderBy(@event => @event.Version),
            wasAlreadyCommitted: false,
            expectedEventCount: eventList.Length);
    }

    /// <inheritdoc />
    public Task<IReadOnlyStream?> FetchForReadingAsync(Guid streamId, CancellationToken cancellationToken = default)
        => FetchForReadingAsync(string.Empty, streamId, Guid.Empty, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream?> FetchForReadingAsync(Guid streamId, Guid tenantId, CancellationToken cancellationToken = default)
        => FetchForReadingAsync(string.Empty, streamId, tenantId, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream?> FetchForReadingAsync(string streamType, Guid streamId, CancellationToken cancellationToken = default)
        => FetchForReadingAsync(streamType, streamId, Guid.Empty, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyStream?> FetchForReadingAsync(string streamType, Guid streamId, Guid tenantId, CancellationToken cancellationToken = default)
    {
        var stream = await db.MatchingStreams(streamType, streamId, tenantId)
            .AsNoTracking()
            .Include(x => x.Events)
            .FirstOrDefaultAsync(cancellationToken);
        if (stream is null) return null;
        return new DbContextStream(stream, db);
    }

    /// <inheritdoc />
    public Task<IReadOnlyStream<T>?> FetchForReadingAsync<T>(Guid streamId, CancellationToken cancellationToken = default) where T : IState, new()
        => FetchForReadingAsync<T>(string.Empty, streamId, Guid.Empty, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream<T>?> FetchForReadingAsync<T>(Guid streamId, Guid tenantId, CancellationToken cancellationToken = default) where T : IState, new()
        => FetchForReadingAsync<T>(string.Empty, streamId, tenantId, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream<T>?> FetchForReadingAsync<T>(string streamType, Guid streamId, CancellationToken cancellationToken = default) where T : IState, new()
        => FetchForReadingAsync<T>(streamType, streamId, Guid.Empty, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyStream<T>?> FetchForReadingAsync<T>(string streamType, Guid streamId, Guid tenantId, CancellationToken cancellationToken = default) where T : IState, new()
    {
        var snapshot = _snapshots?.LoadSnapshot<T>(db, streamType, streamId, tenantId);
        var snapshotVersion = snapshot?.Version ?? 0;

        var stream = await db.MatchingStreams(streamType, streamId, tenantId)
            .AsNoTracking()
            .Include(x => x.Events.Where(e => e.Version > snapshotVersion))
            .FirstOrDefaultAsync(cancellationToken);
        if (stream is null) return null;
        return new DbContextStream<T>(stream, db, DeserializeSnapshot<T>(snapshot));
    }

    /// <inheritdoc />
    public Task<IReadOnlyStream?> FetchForReadingAsync(Guid streamId, long version, CancellationToken cancellationToken = default)
        => FetchForReadingAsync(string.Empty, streamId, Guid.Empty, version, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream?> FetchForReadingAsync(Guid streamId, Guid tenantId, long version, CancellationToken cancellationToken = default)
        => FetchForReadingAsync(string.Empty, streamId, tenantId, version, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream?> FetchForReadingAsync(string streamType, Guid streamId, long version, CancellationToken cancellationToken = default)
        => FetchForReadingAsync(streamType, streamId, Guid.Empty, version, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyStream?> FetchForReadingAsync(string streamType, Guid streamId, Guid tenantId, long version, CancellationToken cancellationToken = default)
    {
        var stream = await db.MatchingStreams(streamType, streamId, tenantId)
            .AsNoTracking()
            .Include(x => x.Events.Where(x => x.Version <= version))
            .FirstOrDefaultAsync(cancellationToken);
        if (stream is null) return null;
        stream.CurrentVersion = Math.Min(version, stream.CurrentVersion);
        return new DbContextStream(stream, db);
    }

    /// <inheritdoc />
    public Task<IReadOnlyStream<T>?> FetchForReadingAsync<T>(Guid streamId, long version, CancellationToken cancellationToken = default) where T : IState, new()
        => FetchForReadingAsync<T>(string.Empty, streamId, Guid.Empty, version, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream<T>?> FetchForReadingAsync<T>(Guid streamId, Guid tenantId, long version, CancellationToken cancellationToken = default) where T : IState, new()
        => FetchForReadingAsync<T>(string.Empty, streamId, tenantId, version, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyStream<T>?> FetchForReadingAsync<T>(string streamType, Guid streamId, long version, CancellationToken cancellationToken = default) where T : IState, new()
        => FetchForReadingAsync<T>(streamType, streamId, Guid.Empty, version, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyStream<T>?> FetchForReadingAsync<T>(string streamType, Guid streamId, Guid tenantId, long version, CancellationToken cancellationToken = default) where T : IState, new()
    {
        var snapshot = _snapshots?.LoadSnapshot<T>(db, streamType, streamId, tenantId);
        if (snapshot?.Version > version)
        {
            snapshot = null;
        }

        var snapshotVersion = snapshot?.Version ?? 0;
        var stream = await db.MatchingStreams(streamType, streamId, tenantId)
            .AsNoTracking()
            .Include(x => x.Events.Where(x => x.Version > snapshotVersion && x.Version <= version))
            .FirstOrDefaultAsync(cancellationToken);
        if (stream is null) return null;
        stream.CurrentVersion = Math.Min(version, stream.CurrentVersion);
        return new DbContextStream<T>(stream, db, DeserializeSnapshot<T>(snapshot));
    }

    /// <inheritdoc />
    public Task<IStream?> FetchForWritingAsync(Guid streamId, CancellationToken cancellationToken = default)
        => FetchForWritingAsync(string.Empty, streamId, Guid.Empty, cancellationToken);

    /// <inheritdoc />
    public Task<IStream?> FetchForWritingAsync(Guid streamId, Guid tenantId, CancellationToken cancellationToken = default)
        => FetchForWritingAsync(string.Empty, streamId, tenantId, cancellationToken);

    /// <inheritdoc />
    public Task<IStream?> FetchForWritingAsync(string streamType, Guid streamId, CancellationToken cancellationToken = default)
        => FetchForWritingAsync(streamType, streamId, Guid.Empty, cancellationToken);

    /// <inheritdoc />
    public async Task<IStream?> FetchForWritingAsync(string streamType, Guid streamId, Guid tenantId, CancellationToken cancellationToken = default)
    {
        var stream = await LoadWritableStreamAsync(streamType, streamId, tenantId, cancellationToken);
        if (stream is null) return null;
        return new DbContextStream(stream, db);
    }

    /// <inheritdoc />
    public Task<IStream<T>?> FetchForWritingAsync<T>(Guid streamId, CancellationToken cancellationToken = default) where T : IState, new()
        => FetchForWritingAsync<T>(string.Empty, streamId, Guid.Empty, cancellationToken);

    /// <inheritdoc />
    public Task<IStream<T>?> FetchForWritingAsync<T>(Guid streamId, Guid tenantId, CancellationToken cancellationToken = default) where T : IState, new()
        => FetchForWritingAsync<T>(string.Empty, streamId, tenantId, cancellationToken);

    /// <inheritdoc />
    public Task<IStream<T>?> FetchForWritingAsync<T>(string streamType, Guid streamId, CancellationToken cancellationToken = default) where T : IState, new()
        => FetchForWritingAsync<T>(streamType, streamId, Guid.Empty, cancellationToken);

    /// <inheritdoc />
    public async Task<IStream<T>?> FetchForWritingAsync<T>(string streamType, Guid streamId, Guid tenantId, CancellationToken cancellationToken = default) where T : IState, new()
    {
        var stream = await LoadWritableStreamAsync(streamType, streamId, tenantId, cancellationToken);
        if (stream is null) return null;
        return new DbContextStream<T>(stream, db);
    }

    private async Task<DbStream?> LoadWritableStreamAsync(
        string streamType, Guid streamId, Guid tenantId, CancellationToken cancellationToken)
    {
        var row = await db.MatchingStreams(streamType, streamId, tenantId)
            .AsTracking()
            .Include(s => s.Events)
            .Select(s => new { Stream = s, s.CurrentVersion, s.UpdatedTimestamp })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null ? null : RefreshVersion(row.Stream, row.CurrentVersion, row.UpdatedTimestamp);
    }

    private DbStream RefreshVersion(DbStream stream, long version, DateTimeOffset updated)
    {
        // EF may reuse an older tracked instance. Scalars projected alongside it
        // come from the current query, without a second read or a new race window.
        if (stream.CurrentVersion != version)
        {
            var entry = db.Entry(stream);
            if (!db.ChangeTracker.AutoDetectChangesEnabled) entry.DetectChanges();
            if (entry.State == EntityState.Unchanged)
            {
                stream.CurrentVersion = version;
                stream.UpdatedTimestamp = updated;
                entry.OriginalValues.SetValues(stream);
            }
        }

        return stream;
    }

    /// <inheritdoc />
    public IStream StartStream(Guid streamId, params IEnumerable<object> events)
        => StartStream(string.Empty, streamId, Guid.Empty, events);

    /// <inheritdoc />
    public IStream StartStream(Guid streamId, Guid tenantId, params IEnumerable<object> events)
        => StartStream(string.Empty, streamId, tenantId, events);

    /// <inheritdoc />
    public IStream StartStream(string streamType, Guid streamId, params IEnumerable<object> events)
        => StartStream(streamType, streamId, Guid.Empty, events);

    /// <inheritdoc />
    public IStream StartStream(string streamType, Guid streamId, Guid tenantId, params IEnumerable<object> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var eventList = events.ToArray();
        ValidateEventPayloads(eventList, nameof(events));

        var dbStream = new DbStream
        {
            Id = streamId,
            StreamType = streamType,
            CurrentVersion = 0,
            CreatedTimestamp = DateTime.UtcNow,
            UpdatedTimestamp = DateTime.UtcNow,
            TenantId = tenantId
        };
        db.Add(dbStream);
        var stream = new DbContextStream(dbStream, db);

        stream.Append(eventList);
        return stream;
    }

    /// <inheritdoc />
    public IStream<T> StartStream<T>(Guid streamId, params IEnumerable<object> events) where T : IState, new()
        => StartStream<T>(string.Empty, streamId, Guid.Empty, events);

    /// <inheritdoc />
    public IStream<T> StartStream<T>(Guid streamId, Guid tenantId, params IEnumerable<object> events) where T : IState, new()
        => StartStream<T>(string.Empty, streamId, tenantId, events);

    /// <inheritdoc />
    public IStream<T> StartStream<T>(string streamType, Guid streamId, params IEnumerable<object> events) where T : IState, new()
        => StartStream<T>(streamType, streamId, Guid.Empty, events);

    /// <inheritdoc />
    public IStream<T> StartStream<T>(string streamType, Guid streamId, Guid tenantId, params IEnumerable<object> events) where T : IState, new()
    {
        ArgumentNullException.ThrowIfNull(events);
        var eventList = events.ToArray();
        ValidateEventPayloads(eventList, nameof(events));

        var dbStream = CreateStream(streamType, streamId, tenantId);
        var stream = new DbContextStream<T>(dbStream, db);

        stream.Append(eventList);
        return stream;
    }

    private DbStream CreateStream(string streamType, Guid streamId, Guid tenantId)
    {
        var dbStream = new DbStream
        {
            Id = streamId,
            StreamType = streamType,
            CurrentVersion = 0,
            CreatedTimestamp = DateTime.UtcNow,
            UpdatedTimestamp = DateTime.UtcNow,
            TenantId = tenantId
        };

        db.Add(dbStream);
        return dbStream;
    }

    private PreparedEvent[] PrepareEvents(IEnumerable<object> events)
    {
        return events.Select(@event =>
        {
            var append = @event as EventToAppend;
            var eventData = append?.Data ?? @event;
            var metadata = append?.Metadata;
            var eventType = eventData.GetType();

            return new PreparedEvent(
                append?.EventId,
                _eventTypes?.ResolveName(eventType) ?? EventTypeNameHelper.ToSnakeCase(eventType),
                _serializer.Serialize(eventData, eventType),
                metadata?.CorrelationId,
                metadata?.CausationId,
                metadata?.Actor,
                EventHeaders.Serialize(metadata?.Headers ?? new Dictionary<string, string>()),
                _eventTypes?.ResolveSchemaVersion(eventType) ?? 1);
        }).ToArray();
    }

    private static Guid[] ValidateEventIds(PreparedEvent[] events)
    {
        if (events.Any(@event => @event.EventId.HasValue)
            && events.Any(@event => !@event.EventId.HasValue))
        {
            throw new ArgumentException(
                "Every event in a retryable append must have a caller-supplied identifier.",
                nameof(events));
        }

        var eventIds = new HashSet<Guid>();
        foreach (var @event in events)
        {
            if (@event.EventId == Guid.Empty)
            {
                throw new ArgumentException("Event identifiers cannot be empty.", nameof(events));
            }

            if (@event.EventId.HasValue && !eventIds.Add(@event.EventId.Value))
            {
                throw new ArgumentException(
                    $"Event identifier '{@event.EventId}' is repeated within the append batch.",
                    nameof(events));
            }
        }

        return eventIds.ToArray();
    }

    private async Task<AppendResult?> TryResolveEventIdRetryAsync(
        string streamType,
        Guid streamId,
        Guid tenantId,
        ExpectedVersion expectedVersion,
        IReadOnlyList<PreparedEvent> preparedEvents,
        Guid[] suppliedIds,
        CancellationToken cancellationToken,
        Exception? innerException = null)
    {
        if (suppliedIds.Length == 0)
        {
            return null;
        }

        var storedEvents = await db.Set<DbEvent>()
            .AsNoTracking()
            .Where(@event => suppliedIds.Contains(@event.EventId))
            .ToListAsync(cancellationToken);
        if (storedEvents.Count == 0)
        {
            return null;
        }

        var firstConflictingId = storedEvents[0].EventId;
        if (suppliedIds.Length != preparedEvents.Count || storedEvents.Count != preparedEvents.Count)
        {
            throw CreateEventIdConflict(firstConflictingId, innerException);
        }

        var storedById = storedEvents.ToDictionary(@event => @event.EventId);
        var orderedStoredEvents = new DbEvent[preparedEvents.Count];
        for (var index = 0; index < preparedEvents.Count; index++)
        {
            var prepared = preparedEvents[index];
            if (!prepared.EventId.HasValue
                || !storedById.TryGetValue(prepared.EventId.Value, out var stored)
                || stored.StreamId != streamId
                || stored.StreamType != streamType
                || stored.TenantId != tenantId
                || !Matches(prepared, stored))
            {
                throw CreateEventIdConflict(prepared.EventId ?? firstConflictingId, innerException);
            }

            orderedStoredEvents[index] = stored;
        }

        var firstVersion = orderedStoredEvents[0].Version;
        for (var index = 0; index < orderedStoredEvents.Length; index++)
        {
            if (orderedStoredEvents[index].Version != firstVersion + index)
            {
                throw CreateEventIdConflict(orderedStoredEvents[index].EventId, innerException);
            }
        }

        var previousVersion = firstVersion - 1;
        if ((expectedVersion.Mode == ExpectedVersionMode.NoStream && previousVersion != 0)
            || (expectedVersion.Mode == ExpectedVersionMode.Exact
                && previousVersion != expectedVersion.Version))
        {
            throw CreateEventIdConflict(firstConflictingId, innerException);
        }

        return new AppendResult(
            streamId,
            streamType,
            tenantId,
            previousVersion,
            orderedStoredEvents[^1].Version,
            orderedStoredEvents
                .Select(@event => new AppendedEventInfo(@event.EventId, @event.Version, @event.Sequence))
                .ToArray(),
            wasAlreadyCommitted: true);
    }

    private static AppendResult CreateResult(
        string streamType,
        Guid streamId,
        Guid tenantId,
        long previousVersion,
        long currentVersion,
        IEnumerable<DbEvent> committedEvents,
        bool wasAlreadyCommitted,
        int expectedEventCount)
    {
        var events = committedEvents
            .Select(@event => new AppendedEventInfo(
                @event.EventId,
                @event.Version,
                @event.Sequence))
            .ToArray();

        if (events.Length != expectedEventCount
            || events.Length != currentVersion - previousVersion)
        {
            throw new InvalidOperationException(
                $"The committed append result for stream '{streamType}/{streamId}' is incomplete.");
        }

        return new AppendResult(
            streamId,
            streamType,
            tenantId,
            previousVersion,
            currentVersion,
            events,
            wasAlreadyCommitted);
    }

    private static bool Matches(PreparedEvent prepared, DbEvent stored)
    {
        return string.Equals(prepared.TypeName, stored.TypeName, StringComparison.Ordinal)
            && SerializedValuesEqual(prepared.Data, stored.Data)
            && prepared.CorrelationId == stored.CorrelationId
            && prepared.CausationId == stored.CausationId
            && string.Equals(prepared.Actor, stored.Actor, StringComparison.Ordinal)
            && SerializedValuesEqual(prepared.Headers, stored.Headers)
            && prepared.SchemaVersion == stored.SchemaVersion;
    }

    private static bool SerializedValuesEqual(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            using var leftDocument = JsonDocument.Parse(left);
            using var rightDocument = JsonDocument.Parse(right);
            return JsonElement.DeepEquals(leftDocument.RootElement, rightDocument.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static EventStoreIdempotencyConflictException CreateEventIdConflict(
        Guid eventId,
        Exception? innerException)
    {
        return new EventStoreIdempotencyConflictException(
            $"Event identifier '{eventId}' was already committed as part of a different append.",
            eventId,
            innerException);
    }

    private void DiscardFailedAppend(IReadOnlyList<PendingEntry> pendingChanges)
    {
        // Inline handlers and projections can add, edit or remove rows inside SaveChanges.
        // Inspect the failed unit of work while the caller's changes are still suppressed.
        var callerEntities = pendingChanges.Select(change => change.Entity)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        var changes = db.ChangeTracker.Entries()
            .Where(entry => PendingEntry.IsPending(entry.State) && !callerEntities.Contains(entry.Entity))
            .ToArray();

        foreach (var entry in changes)
        {
            if (entry.State == EntityState.Added || entry.Entity is DbEvent or DbStream or DbSnapshot)
            {
                entry.State = EntityState.Detached;
            }
            else
            {
                entry.CurrentValues.SetValues(entry.OriginalValues);
                entry.State = EntityState.Unchanged;
            }
        }
    }

    private static bool IncludesEventStoreWrite(DbUpdateException exception) =>
        exception.Entries.Any(entry => entry.Entity is DbEvent or DbStream or DbSnapshot);

    private async Task<long?> GetActualVersionAsync(string streamType, Guid streamId, Guid tenantId, CancellationToken cancellationToken)
    {
        return await db.MatchingStreams(streamType, streamId, tenantId)
            .AsNoTracking()
            .Select(stream => (long?)stream.CurrentVersion)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static void ValidateNoPendingTargetChanges(
        IEnumerable<PendingEntry> pendingChanges,
        string streamType,
        Guid streamId,
        Guid tenantId)
    {
        var hasPendingTargetChanges = pendingChanges.Any(change =>
            change.Entity switch
            {
                DbStream stream => stream.Id == streamId
                    && stream.StreamType == streamType
                    && stream.TenantId == tenantId,
                DbEvent @event => @event.StreamId == streamId
                    && @event.StreamType == streamType
                    && @event.TenantId == tenantId,
                DbSnapshot snapshot => snapshot.StreamId == streamId
                    && snapshot.StreamType == streamType
                    && snapshot.TenantId == tenantId,
                _ => false
            });
        if (hasPendingTargetChanges)
        {
            throw new InvalidOperationException(
                "Persist pending changes for the target stream before starting an append operation.");
        }
    }

    private static void ValidateEventPayloads(IEnumerable<object> events, string parameterName)
    {
        foreach (var @event in events)
        {
            ArgumentNullException.ThrowIfNull(@event, parameterName);
            var append = @event as EventToAppend;
            if (append?.EventId == Guid.Empty)
            {
                throw new ArgumentException("Event identifiers cannot be empty.", parameterName);
            }

            var eventData = append?.Data ?? @event;
            ArgumentNullException.ThrowIfNull(eventData, parameterName);
            if (append is not null)
            {
                ArgumentNullException.ThrowIfNull(append.Metadata, parameterName);
            }

            var eventType = eventData.GetType();
            if (eventType.IsValueType)
            {
                throw new ArgumentException(
                    $"Event payload type '{eventType.FullName}' is a value type. Event payloads must be reference types.",
                    parameterName);
            }
        }
    }

    private static bool IsUniqueConstraintViolation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (GetStringProperty(current, "SqlState") == "23505")
            {
                return true;
            }

            if (GetIntProperty(current, "Number") is 2601 or 2627)
            {
                return true;
            }

            // SQLite code 19 also includes NOT NULL, CHECK and foreign key failures.
            // Only PRIMARYKEY, UNIQUE and ROWID represent duplicate keys.
            if (GetIntProperty(current, "SqliteExtendedErrorCode") is 1555 or 2067 or 2579)
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetStringProperty(Exception exception, string propertyName)
    {
        return exception.GetType().GetProperty(propertyName)?.GetValue(exception) as string;
    }

    private static int? GetIntProperty(Exception exception, string propertyName)
    {
        return exception.GetType().GetProperty(propertyName)?.GetValue(exception) as int?;
    }

    private static EventStoreConcurrencyException CreateConcurrencyException(
        string streamType,
        Guid streamId,
        Guid tenantId,
        ExpectedVersion expectedVersion,
        long? actualVersion,
        string message,
        Exception? innerException = null)
    {
        return new EventStoreConcurrencyException(
            streamType,
            streamId,
            tenantId,
            expectedVersion,
            actualVersion,
            message,
            innerException);
    }

    private static SnapshotRegistry? ResolveSnapshotRegistry(DbContext db)
    {
        try
        {
            var options = db.GetService<IDbContextOptions>();
            var appProvider = options.Extensions
                .OfType<CoreOptionsExtension>()
                .FirstOrDefault()
                ?.ApplicationServiceProvider;

            return appProvider?.GetService<SnapshotRegistry>();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static TService? ResolveService<TService>(DbContext db)
        where TService : class
    {
        try
        {
            var options = db.GetService<IDbContextOptions>();
            var appProvider = options.Extensions
                .OfType<CoreOptionsExtension>()
                .FirstOrDefault()
                ?.ApplicationServiceProvider;

            return appProvider?.GetService<TService>();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private T? DeserializeSnapshot<T>(DbSnapshot? snapshot)
        where T : IState, new()
        => snapshot is null
            ? default
            : (T?)_serializer.Deserialize(snapshot.Data, typeof(T));

    private sealed record PreparedEvent(
        Guid? EventId,
        string TypeName,
        string Data,
        Guid? CorrelationId,
        Guid? CausationId,
        string? Actor,
        string Headers,
        int SchemaVersion);
}
