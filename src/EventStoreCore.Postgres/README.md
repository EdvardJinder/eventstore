# EventStoreCore.Postgres

[Upgrade from 1.0.1 or 1.0.2-beta.3 to 1.1.0](https://github.com/EdvardJinder/eventstore/blob/main/docs/upgrading-to-1.1.md)

PostgreSQL persistence configuration for EventStoreCore using EF Core and Npgsql.

## Setup

Register your application `DbContext`, configure the EventStore model in
`OnModelCreating`, and tell EventStoreCore to reuse that context:

```csharp
using EventStoreCore;
using EventStoreCore.Postgres;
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
    options => options.UseNpgsql(connectionString));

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

- Event payloads and snapshots use PostgreSQL `jsonb` columns.
- Stream identity is `(Id, StreamType, TenantId)`.
- Event ordering within a stream is protected by a unique
  `(StreamId, StreamType, TenantId, Version)` index.
- `EventId` is a generated or caller-supplied GUID with a global uniqueness
  constraint; consumers must not rely on GUID ordering.
- Global event-log reads use the generated `Events.Sequence` primary key and
  indexes on `(TenantId, Sequence)` and `(StreamType, Sequence)`. A hash index
  on `Events.TypeName` supports equality filters on logical event names.
- Registered event-store and entity-outbox writers acquire a PostgreSQL
  transaction-scoped advisory lock before generated sequence allocation and
  hold it through commit. This makes sequence checkpoints gap-safe; rollbacks
  can leave gaps but lower sequences cannot commit late.
- Inline projections share the append transaction. Subscription and eventual
  projection delivery is at-least-once.
- Daemons require an application-provided `IDistributedLockProvider`.

Provider-specific database migrations remain application owned. Review generated
migrations when upgrading EventStoreCore, especially changes to keys, indexes,
or required metadata columns. Existing databases need a migration that makes
`Events.Sequence` the generated primary key and adds the unique stream-version
index.

The commit-ordering change itself has no schema migration. Upgrade every writer
for a database together; a mixed deployment or direct SQL writer that does not
acquire the advisory lock can invalidate the checkpoint fence. Sequence-
allocating transactions serialize until commit, so keep explicit transactions
short and replay or rebuild consumers whose old checkpoints may already have
skipped an event. A direct SQL writer participates by calling
`pg_advisory_xact_lock(1163281236, 1397048149)` in its transaction before the
first insert into `Events` or `OutboxMessages`.

## Upgrading event names

Keep `Events.TypeName` as `text`. A B-tree on `(TypeName, Sequence)` can exceed
PostgreSQL's index entry size limit when migrating existing names or writing
new ones. The limit depends on the encoded size and compression of each entry.

- From 1.0.1, generate an application migration that creates the index with
  `CREATE INDEX "IX_Events_TypeName" ON "Events" USING hash ("TypeName")`.
  Keep historical names intact.
- If an unapplied beta migration creates `IX_Events_TypeName_Sequence`,
  regenerate or correct it before applying it. A later migration cannot prevent
  that step from failing.
- If the beta index already exists, generate a migration to drop it and create
  the hash index. Test any downgrade that would recreate the B-tree against
  all names written since the upgrade.

PostgreSQL checks the full name for equality. The
[hash index](https://www.postgresql.org/docs/17/hash-index.html) does not
provide sequence order. For frequent event types, PostgreSQL may scan the
sequence range instead. Check query plans with a representative distribution
of names.

## Upgrading the entity outbox

The optional `UseEntityOutbox()` model stores full logical names in
`OutboxMessages.TypeName` as `text`. When upgrading from the beta, generate an
EF Core migration that drops the `IX_OutboxMessages_TypeName_Sequence` B-tree
and creates `IX_OutboxMessages_TypeName` using `hash ("TypeName")`. Apply it
before saving long names. The old index can reject a message and roll back
the entire entity save.

Keep existing messages, sequence values and subscription checkpoints intact.
Test a downgrade against the names in the table before recreating the B-tree.
