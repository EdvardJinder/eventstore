# EventStoreCore

[Upgrade from 1.0.1 or 1.0.2-beta.3 to 1.1.0](https://github.com/EdvardJinder/eventstore/blob/main/docs/upgrading-to-1.1.md)

EventStoreCore provides event sourcing, projections, subscriptions, scheduler-backed delayed work, and a standalone EF entity outbox for .NET applications.

## Install

```bash
dotnet add package EventStoreCore
```

Add the provider packages you need:

- `EventStoreCore.Postgres`, `EventStoreCore.SqlServer`, or `EventStoreCore.Sqlite`
- `EventStoreCore.Hangfire` for Hangfire-backed delayed work
- `EventStoreCore.Quartz` for Quartz-backed delayed work
- `EventStoreCore.TickerQ` for TickerQ-backed delayed work

Applications own their `DbContext`, database connection, and EF Core migrations.
Call the selected provider's `UseEventStore()` from `OnModelCreating`, then call
`ExistingDbContext<TDbContext>()` during EventStoreCore registration. Inline
appends and projections use that context and transaction. Daemon lock
infrastructure remains application-owned.

## Highlights

- Inline and eventual projections
- Transactional inline event handlers for stream and EF entity events
- Subscription daemons with checkpointing
- Stable global event-log paging across streams
- Atomic domain-event capture from ordinary EF entities
- Standalone outbox reader and independently checkpointed outbox subscriptions
- Stable outbox subscription identities and recovery/replay management
- Replay-aware scheduler integrations
- Provider packages for common infrastructure

## Behavioral guarantees

- Stream identity consists of stream ID, stream type, and tenant ID.
- Event versions are ordered within that complete stream identity.
- Event IDs are generated or caller-supplied GUIDs with a uniqueness constraint;
  their values are stable deduplication keys, not a source of ordering.
- `AppendOperation` can carry caller-supplied event IDs. Exact retries recover a
  compact `AppendResult`; conflicting reuse throws
  `EventStoreIdempotencyConflictException`.
- Inline projections participate in the append transaction.
- Inline event handlers can add tracked state to the originating `SaveChanges`;
  failures abort that save.
- Subscriptions and eventual projections are at-least-once and consumers must be
  idempotent.
- Provider-specific storage types and migration considerations are documented by
  the PostgreSQL, SQL Server, and SQLite packages.

## Multiple outbox contexts

Register `AddEntityOutbox<TDbContext>` for each context and
`AddEntityOutboxDaemon<TDbContext>` for each outbox to dispatch. Each daemon
uses the corresponding reader, serializer settings and checkpoint table.
Subscription registrations, daemon options and the lock provider are shared.

The default `IOutboxReader` uses the first registered outbox context. The
default `IOutboxSubscriptionManager` uses the first registered daemon's
context. Inject the scoped `EntityOutboxManager<TDbContext>` to inspect,
pause or replay subscriptions for a specific daemon.

## Outbox replay and cleanup

A scoped manager can be reused after another worker has advanced or faulted
the subscription. Under the subscription lock, the manager refreshes the
checkpoint before changing it, including when the context defaults to
`NoTracking`. Unrelated application edits remain pending even when
`AutoDetectChangesEnabled` is false. Save or discard local edits to that same
checkpoint before using the manager.

`IOutboxReader.CleanupAsync` waits for all registered subscriptions to have
checkpoints and limits deletion to the slowest persisted position. The
database checks the limit again in the delete statement. A replay committed
before that statement rewinds the limit, including a replay in another
process. Run cleanup with the default transaction settings so the statement
can see newly committed checkpoints. An existing snapshot transaction may
still see older positions. Replay only covers retained messages. Once
cleanup has deleted messages, resetting the checkpoint cannot restore them.

## Inline event handlers

Use `AddInlineEventHandlers<TDbContext>` for local domain reactions that must be
atomic with the outer save. Handlers implement `IInlineEventHandler<TEvent>`,
are resolved from the committing context's scope, and may handle stream events,
entity-outbox events, or both. When a handler changes a previously captured
entity, capture rechecks its events. Handlers can see successive payloads,
but only the final events are written to the outbox. Failed saves discard
generated messages and leave application changes tracked for the caller.

Inline handlers may only mutate tracked state in that context. Nested saves,
stream appends, direct SQL, remote I/O, and separate contexts are outside the
contract. Use stream or outbox subscriptions for durable post-commit work.

## Idempotent writes

Use `IEventStore.AppendAsync(AppendOperation)` for retry-safe writes. The
operation carries caller-supplied global event IDs. Metadata and identity
wrappers compose in either order:

```csharp
var result = await eventStore.AppendAsync(
    new AppendOperation(
        streamId,
        ExpectedVersion.Exact(7),
        [payload.WithEventId(eventId).WithMetadata(metadata)])
    {
        StreamType = "orders",
        TenantId = tenantId
    },
    cancellationToken);
```

The compact overload checks the stream version and supplied IDs without
loading historical events. When a snapshot is due, the store reads the events
since the oldest required snapshot. Creating the first snapshot or rebuilding
an incompatible one can require the full history. Overloads that return
`IReadOnlyStream` still read the complete stream after committing.

The first successful attempt enforces `ExpectedVersion`. If the event IDs
are already present, an exact retry recovers the original version range and
event identities without loading the stream. If another writer commits the
same IDs between the ID lookup and the stream read, the store verifies the
whole batch before checking the stream version. Both paths return the
original result with `WasAlreadyCommitted = true`.

If concurrent writers both reach `SaveChanges`, inline handlers can run in
both contexts. An inline insert keyed by event ID can hit a unique constraint
before the stream write. The store checks the entire committed batch against
the caller's IDs before returning `WasAlreadyCommitted = true`. The losing
append discards its tracked changes so a later save cannot persist a second
reaction. Changes already pending when the caller started the append are
preserved. An unrelated key collision with no matching IDs or competing
stream write still raises the original `DbUpdateException`.

Reusing an event ID for a different request throws
`EventStoreIdempotencyConflictException`. A different writer racing for the
same stream version with new IDs still gets `EventStoreConcurrencyException`.

Retry equality covers stream identity, expected version, event order, configured
serialized payload, logical event type, schema version, metadata, and event IDs.
Every event in a retryable batch must have a caller-supplied ID so the complete
batch can be proven identical. The existing event-ID uniqueness constraint is
the only persistence required.

## Bounded stream reads

Use `ReadPageAsync` for explicit pages or `ReadAsync` for cancellation-aware
asynchronous enumeration. `StreamReadOptions` supports inclusive forward and
backward version boundaries. Each page first captures the current stream
version, and its event query excludes later appends. Events are ordered by
stream version; ranges outside the stream are empty. A missing stream returns
`null` from `ReadPageAsync` and produces an empty asynchronous sequence.

Paged reads always read persisted events and do not use aggregate snapshots.
`FetchForReadingAsync<TState>` remains the state-rehydration API and may use a
compatible snapshot. Historical typed reads only use a snapshot whose stream
version is not newer than the requested historical version.

The version argument to `FetchForReadingAsync` limits the stream history.
Both typed and untyped historical reads use the same event registrations,
aliases, schema upcasters and serializer as reads of the latest version.

## Global event-log reads

Inject the scoped `IEventLogReader` registered by
`ExistingDbContext<TDbContext>()`, or use `dbContext.EventLog`, to read across
all streams in ascending global sequence order.

```csharp
var page = await eventLogReader.ReadPageAsync(new EventLogReadOptions
{
    AfterSequence = checkpoint,
    TenantId = tenantId,
    StreamTypes = ["orders"],
    EventTypes = ["order_created"],
    MaxCount = 500
}, ct);
```

Pages expose the highest currently committed unfiltered `HeadSequence`, bounded
by an explicit `ThroughSequence`, and an exclusive `NextSequence` cursor. Async
enumeration freezes that sequence bound automatically. Filters run in the
database before paging. Event aliases, serializers, and schema upcasters are
applied during materialization.

PostgreSQL and SQL Server contexts registered through
`ExistingDbContext<TDbContext>()` acquire a provider transaction lock before
allocating generated event or entity-outbox sequences. The lock is retained
through commit, so `HeadSequence` is a strict commit fence and a durable
`Sequence > checkpoint` consumer cannot permanently skip a later commit.
Rollbacks may still leave sequence gaps.

The fix requires all writers for the same database to use the updated
registration. Quiesce writers during rollout rather than mixing old and new
writer versions, then replay subscriptions or rebuild projections whose
existing checkpoints may already have skipped an event. Direct SQL writers must
participate in the same provider lock contract. No schema migration is needed,
but sequence-allocating transactions are serialized until commit.

Add an application migration that makes `Events.Sequence` the generated primary
key and adds the unique stream-identity/version index plus the tenant and
stream-type sequence indexes when upgrading an existing database. For event
type filters, PostgreSQL uses a hash index on `TypeName`, SQLite indexes
`(TypeName, Sequence)` and SQL Server uses `(Sequence) INCLUDE (TypeName)`.

## Event metadata

Wrap a payload with `payload.WithMetadata(new EventMetadata(...))` to persist
correlation ID, causation ID, actor, and application headers. Read events expose
those immutable values plus the authoritative logical event type, stream type,
tenant, stream version, and global sequence. Transport integrations should map
reserved values to their native correlation/causation fields where available
and preserve application headers without treating transport-specific concepts
as Core metadata.

Existing rows remain compatible with null correlation, causation, and actor
values, `{}` headers, and schema version `1`. Migrations should add those event
columns with those defaults before deploying writers that use metadata.

### Propagation conventions

Core metadata remains transport-neutral. Integration code should apply these
stable mappings and preserve values rather than generating new identities at
each hop:

| EventStoreCore | CloudEvents | MassTransit | Durable Task input/envelope |
|---|---|---|---|
| `IEvent.Id` | `id` | `MessageId` or a dedicated source-event header | source event ID used for activity/orchestration deduplication |
| `CorrelationId` | `correlationid` extension | `CorrelationId` | application correlation ID |
| `CausationId` | `causationid` extension | `InitiatorId` or a dedicated causation header | triggering event/message ID |
| `Actor` | `actor` extension | application header | application actor field |
| application headers | non-conflicting extension attributes | application headers | serialized application headers |
| logical event type/schema version | `type` plus `schemaversion` | message type plus schema-version header | explicit event type and schema-version fields |
| stream type, tenant, stream version, global sequence | extension attributes | headers | explicit ordering and tenant fields |

Reserved transport fields must not be copied into application headers. Replay
may deliver the same source event again, so downstream publishers and workflow
starters should use `IEvent.Id` as the stable deduplication key. Correlation IDs
group a business operation; they are not delivery-deduplication keys.

## Serialization and schema evolution

Event and snapshot payloads use `IEventStoreSerializer`. Configure a replacement
with `UseSerializer` or configure the default JSON implementation with
`UseSystemTextJson`. A format change must remain backward-readable or be paired
with explicit schema-version changes.

Register logical event names and current schema versions with
`AddEvent<T>("logical_name", schemaVersion, ...)`. Version upcasters form an
explicit chain; each source version can have exactly one next step, steps run in
ascending version order, and missing steps fail materialization. Snapshot
registrations also have a schema version. A mismatch rebuilds from events by
default, or can throw when the application wants to run an explicit snapshot
migration first.

You can register `AddEntityOutbox` and `AddEventStore` in either order. Both
use the same event names, aliases and upcasters. When both register a type
under the same name, the event store selects the stream schema version.
Outbox rows have no numeric schema version, so the outbox reader uses names,
aliases and name-based upcasters. Use distinct logical names for different
outbox payload shapes.

If you relied on numeric stream upcasters in 1.0.2-beta.3, stop old writers
and verify the historical payloads before starting the new dispatcher. For
example, when every `work` message through outbox sequence 42 is version 1
and later messages have the current format, reuse the numeric upcasters
registered for `work` in `AddEventStore`:

```csharp
services.AddEntityOutbox<AppDbContext>(outbox =>
    outbox.UseLegacySchema("work", throughSequence: 42, schemaVersion: 1));
```

This opt-in rule applies to one canonical name in one context across all
tenants. It changes reads through the inclusive boundary, leaving writes
and persisted data unchanged. Missing or failing conversions stop dispatch
at that message, even with `Skip` or `Custom`. Mixed formats without a
verified boundary require an application-specific data migration.

Database migrations should add `Events.SchemaVersion` and
`Snapshots.SchemaVersion` as non-null integers defaulting to `1`, alongside the
metadata columns described above. Backfill and validate historical fixtures
before removing defaults.

See the repository README for the full setup and examples:

- [Repository README](https://github.com/EdvardJinder/eventstore/blob/main/README.md)
