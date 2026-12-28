# EventStoreCore.SqlServer

[Upgrade from 1.0.1 or 1.0.2-beta.3 to 1.1.0](https://github.com/EdvardJinder/eventstore/blob/main/docs/upgrading-to-1.1.md)

SQL Server persistence configuration for EventStoreCore using EF Core.

## Setup

Register your application `DbContext`, configure the EventStore model in
`OnModelCreating`, and tell EventStoreCore to reuse that context:

```csharp
using EventStoreCore;
using EventStoreCore.SqlServer;
using Microsoft.EntityFrameworkCore;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.UseEventStore();
    }
}

services.AddDbContext<AppDbContext>(
    options => options.UseSqlServer(connectionString));

services.AddEventStore(builder =>
{
    builder.ExistingDbContext<AppDbContext>();
});
```

`ExistingDbContext<TDbContext>()` does not create or migrate a separate
database. EventStoreCore uses the application-owned context, connection,
transaction, and migrations. Add migrations from the application project after
calling `UseEventStore()`.

## Provider behavior

- Event payloads and snapshots use SQL Server `nvarchar(max)` columns.
- Stream identity is `(Id, StreamType, TenantId)`.
- Event ordering within a stream is protected by a unique
  `(StreamId, StreamType, TenantId, Version)` index.
- `EventId` is a generated or caller-supplied GUID with a global uniqueness
  constraint; consumers must not rely on GUID ordering.
- Global event-log reads use the generated `Events.Sequence` primary key and
  indexes on `(TenantId, Sequence)` and `(StreamType, Sequence)`. The
  `(Sequence) INCLUDE (TypeName)` index supports full event-name comparisons
  within a sequence range. Filtering by name alone can require scanning that
  range.
- Registered event-store and entity-outbox writers acquire a transaction-owned
  SQL Server application lock before generated sequence allocation and hold it
  through commit. This makes sequence checkpoints gap-safe; rollbacks can leave
  gaps but lower sequences cannot commit late.
- Inline projections share the append transaction. Subscription and eventual
  projection delivery is at-least-once.
- With `MultipleActiveResultSets=true` (MARS), EF Core transactions lack savepoints.
  The subscription daemon processes and checkpoints one event per transaction,
  even with larger batch or checkpoint settings. If a handler saves a row on
  the supplied context and then fails, the daemon rolls back that transaction
  before recording the fault. Leave MARS disabled for multi-event batches.
  Check earlier failed deliveries for partial writes before replaying them.
- Daemons require an application-provided `IDistributedLockProvider`.

Provider-specific database migrations remain application owned. Review generated
migrations when upgrading EventStoreCore, especially changes to keys, indexes,
or required metadata columns. Existing databases need a migration that makes
`Events.Sequence` the generated primary key and adds the unique stream-version
index.

The commit-ordering change itself has no schema migration. Upgrade every writer
for a database together; a mixed deployment or direct SQL writer that does not
acquire the application lock can invalidate the checkpoint fence. Sequence-
allocating transactions serialize until commit, so keep explicit transactions
short and replay or rebuild consumers whose old checkpoints may already have
skipped an event. A direct SQL writer participates by acquiring an exclusive
transaction-owned `sp_getapplock` on the resource
`EventStoreCore.SequenceCommitOrder` before the first insert into `Events` or
`OutboxMessages`.

## Stream type and persisted event name comparison

Stream types use ordinal matching in stream reads, writes and stream type
filters. Global event-log and projection filters also compare stored logical
event names exactly, before taking a page or batch. These checks work on
existing tables without a migration.
Use the exact stored name, including case and trailing spaces.

The database key still limits which names can coexist for the same ID and
tenant. For example, on a case-insensitive database with a stream named
`pay`, lookups for `PAY` or `pay ` return no match. `AppendAsync` rejects a
collision with an existing key with `InvalidOperationException` before saving
events. This also applies to `ExpectedVersion.Any`. A conflicting new stream
created with `StartStream` can still fail at `SaveChanges` on the database key.
Even binary SQL Server collations can compare trailing spaces as equal.

Choose names that are distinct under the database collation and use one
consistent spelling in all clients. If older clients used several spellings
for one ID and tenant, review their event history before retrying writes.
The runtime check leaves existing rows unchanged.

## Upgrading event names

When upgrading from 1.0.1, keep `Events.TypeName` as `nvarchar(max)`. The new
`IX_Events_Sequence` index includes the full name as a non-key column. Using
`TypeName` as an index key would cause EF Core to narrow it to `nvarchar(450)`
and the migration would fail for longer names.

- If a pending migration narrows the column, regenerate or correct that
  migration before applying it. A later migration cannot prevent the earlier
  step from failing.
- If you already applied the beta schema, generate a migration that drops
  `IX_Events_TypeName_Sequence`, widens `TypeName` to `nvarchar(max)`, and
  creates the new index. Check for values over 900 bytes with
  `DATALENGTH(TypeName)` before any downgrade to `nvarchar(450)`.

## Upgrading the entity outbox

The optional `UseEntityOutbox()` model stores full logical names in
`OutboxMessages.TypeName` as `nvarchar(max)`. When upgrading from the beta,
generate an EF Core migration that drops `IX_OutboxMessages_TypeName_Sequence`,
widens `TypeName` from `nvarchar(450)` to `nvarchar(max)`, and creates
`IX_OutboxMessages_Sequence` on `(Sequence) INCLUDE (TypeName)`. Apply it
before saving long names. The old column can reject a message and roll back
the entire entity save.

Keep existing messages, sequence values and subscription checkpoints intact.
Check for `DATALENGTH(TypeName) > 900` in `OutboxMessages` before any downgrade
that would restore the old column width.

## Upgrading checkpoint names

SQL Server compares checkpoint names ordinally. Ordinary subscriptions and
projections named `pay`, `PAY` and `pay ` have independent positions. Outbox
registration continues to trim explicit names, so `pay ` and `pay` refer to
one registration name. Use the trimmed name when calling the outbox manager.

The limit is 500 UTF-16 code units (`string.Length`) for each effective name,
including defaults derived from CLR types. A daemon rejects an oversized name
with `ArgumentOutOfRangeException` at startup. Inline projections check before
applying any events. Use shorter explicit names where needed and migrate
existing checkpoint identities before renaming a consumer.

When upgrading from 1.0.1 or a beta, stop the daemons and inline writers.
Generate and review an application EF Core migration before deploying the new
code. Check `Subscriptions` and `ProjectionStatuses` for `UseEventStore()`, and
`OutboxSubscriptions` for `UseEntityOutbox()`.

1. Drop the old clustered primary keys. Keep the existing rows, positions,
   scopes, tenant IDs and failure metadata.
2. Set `SubscriptionAssemblyQualifiedName` in both subscription tables and
   `ProjectionName` in `ProjectionStatuses` to `nvarchar(500)` with collation
   `Latin1_General_100_BIN2`.
3. Add a persisted computed `NameLength` column to each table using
   `ISNULL(DATALENGTH([name column]) / 2, 0)`. Binary collation alone still
   pads trailing spaces during comparisons.
4. Create nonclustered primary keys on the name, `CheckpointScope`, `TenantId`
   and `NameLength`, in that order. The maximum key size is 1,024 bytes,
   within the 1,700-byte nonclustered limit on SQL Server 2016 and later.

Apply the migration before restarting consumers. For direct EF `Find` calls
include `name.Length` as the fourth key value. Direct queries and updates by
name must also compare `NameLength`. The built-in managers do this for you.

Migration preserves each stored checkpoint. If several consumers previously
shared a row, their separate delivery histories cannot be inferred. Check for
missing or duplicate effects before restarting, replaying or rebuilding.
Before downgrading, check for collisions under the old collation and for
names exceeding 440 UTF-16 code units. Either can prevent restoration of the
old 900-byte clustered keys.

## Upgrading scheduler names

`UseEventStore()` configures the `SchedulerEventApplications` table. Provider
and registration names are compared exactly, including case and trailing spaces.
For example, `pay`, `PAY` and `pay ` are three independent actions. Keep the
exact names stable across deployments to preserve replay identity.
The limits are 200 UTF-16 code units for the provider and 500 for the
registration. Longer names raise `ArgumentOutOfRangeException` before the
scheduler runs the action, even when only trailing spaces exceed the limit.

When upgrading a beta database, stop scheduler workers, generate an application
EF Core migration and apply it before starting the new workers. Check that the
migration preserves existing rows in `SchedulerEventApplications` and follows
these steps.

1. Drop the old clustered primary key.
2. Set `ProviderName` and `RegistrationName` to `Latin1_General_100_BIN2`.
   Keep their existing `nvarchar(200)` and `nvarchar(500)` widths.
3. Add persisted computed columns `ProviderNameLength` and
   `RegistrationNameLength`. Each uses `DATALENGTH(name) / 2` to count UTF-16
   code units, including spaces that SQL Server pads during string comparisons.
4. Recreate the primary key as nonclustered on the two names, `TenantId`,
   `EventId` and the two lengths. Its maximum size is 1,440 bytes, within
   the 1,700-byte nonclustered index limit on SQL Server 2016 and later.

The migration preserves pending and completed claims. It cannot reconstruct an
action that an older collation treated as already complete. Check existing jobs
before replaying any affected events. Before downgrading, check for collisions
under the previous collation and rows where
`DATALENGTH(ProviderName) + DATALENGTH(RegistrationName) + 32 > 900`.
Either condition can prevent the old primary key from being restored.
