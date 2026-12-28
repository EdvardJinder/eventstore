# EventStoreCore.Sqlite

[Upgrade from 1.0.1 or 1.0.2-beta.3 to 1.1.0](https://github.com/EdvardJinder/eventstore/blob/main/docs/upgrading-to-1.1.md)

SQLite persistence configuration for EventStoreCore using EF Core.

## Setup

Register your application `DbContext`, configure the EventStore model in
`OnModelCreating`, and tell EventStoreCore to reuse that context:

```csharp
using EventStoreCore;
using EventStoreCore.Sqlite;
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
    options => options.UseSqlite(connectionString));

services.AddEventStore(builder =>
{
    builder.ExistingDbContext<AppDbContext>();
});
```

`ExistingDbContext<TDbContext>()` does not create or migrate a separate
database. EventStoreCore uses the application-owned context, connection,
transaction, and migrations. Add migrations from the application project after
calling `UseEventStore()`.

Applications using the standalone entity outbox should also call
`modelBuilder.UseEntityOutbox()` on the context that owns its tables.

SQLite in-memory databases exist only while their connection remains open. Keep
the connection alive for the full test or application scope when using
`Data Source=:memory:`.

## Provider behavior

- Event payloads, headers, snapshots, and entity-outbox JSON use `TEXT`
  columns.
- `DateTimeOffset` values are normalized to UTC and stored as integer ticks so
  timestamp replay filters and ordering translate in SQLite.
- Stream identity is `(Id, StreamType, TenantId)`.
- Event ordering within a stream is protected by a unique
  `(StreamId, StreamType, TenantId, Version)` index.
- The integer `Events.Sequence` primary key provides the generated global event
  position required by SQLite.
- SQLite permits only one database writer at a time, so generated sequences
  cannot commit out of allocation order and no additional application lock is
  installed. A competing writer can receive `SQLITE_BUSY` after the configured
  busy timeout; applications should retry that transaction.
- `EventId` is a generated or caller-supplied GUID with a global uniqueness
  constraint; consumers must not rely on GUID ordering.
- Inline projections share the append transaction. Subscription and eventual
  projection delivery is at-least-once.
- Daemons require an application-provided `IDistributedLockProvider`. Select an
  implementation appropriate for every process that shares the database.

Provider-specific database migrations remain application owned. SQLite has
limited `ALTER TABLE` support, so review generated table-rebuild migrations
when upgrading EventStoreCore.

## Scheduled work

SQLite allows one writer at a time. For Hangfire, Quartz, and TickerQ
subscriptions, the daemon keeps the distributed subscription lock but opens
no batch transaction. This lets a separate connection commit the claim before
the action runs and record completion before the checkpoint advances. Other
subscriptions retain their batch transaction and savepoints.

Each saved checkpoint survives an interruption. If the daemon stops after
recording completion but before saving the checkpoint, replay skips the
completed action. A pending claim stops progress at that event until the
claim completes or expires. Keep actions idempotent in case a worker stops
after submitting a job but before recording completion.

Upgrade `EventStoreCore` and `EventStoreCore.Sqlite` together. If you use an EF
Core compiled model, regenerate it to include the SQLite setting. This fix
requires no schema migration.

If a subscription already reached `DeadLettered` after
`database is locked`, check the failed event and existing jobs, then call
`ISubscriptionManager.RetryFailedEventAsync` for the affected subscription
and specify the tenant if using per-tenant checkpoints.
