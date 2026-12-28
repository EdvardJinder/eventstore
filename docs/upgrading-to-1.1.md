# Upgrade to EventStoreCore 1.1.0

Upgrade directly from **1.0.1** or **1.0.2-beta.3**. No intermediate package
is required. Keep your existing context, logical names and DI registrations.
Use the steps for the packages and tables you already have.

## 1. Change the package versions together

Set every existing direct `EventStoreCore` and `EventStoreCore.*` reference to
`1.1.0` in the project file, or in `Directory.Packages.props` if you manage
versions centrally. Keep the existing provider. For example, a project that
only references PostgreSQL needs one edit.

```xml
<PackageReference Include="EventStoreCore.Postgres" Version="1.1.0" />
```

Run `dotnet build` and your application tests. Keep targeting .NET 10.
If you use only contracts or adapters without a database, no EF step is needed.

## 2. Check the existing database

From the application's migrations project run the following for each owning
context. Replace `AppDbContext` with its name. Use your normal startup project
and provider arguments if you have more than one.

```sh
dotnet ef migrations has-pending-model-changes --context AppDbContext
```

If EF reports no model changes, check for any existing unapplied migrations
and skip creating a new one. Otherwise, generate **one application migration**
from the last model you deployed. Run this against a restored copy first.

```sh
dotnet ef migrations add UpgradeEventStoreCore110 --context AppDbContext
dotnet ef migrations script LastAppliedMigration UpgradeEventStoreCore110 --context AppDbContext --output upgrade.sql
```

Replace `LastAppliedMigration` with the actual migration name. Review the
generated operations and apply them using your normal deployment process.
If you use custom SQL or `EnsureCreated`, compare your actual schema with
the new model. `EnsureCreated` does not upgrade existing tables.

| Starting point | What to check in the migration |
|---|---|
| 1.0.1 with the event store | Keep event IDs and sequence values. Use the generated `Events.Sequence` primary key and a unique `(StreamId, StreamType, TenantId, Version)` index. Check metadata, schema defaults, snapshots and scheduler tables. |
| [PostgreSQL](../src/EventStoreCore.Postgres/README.md#upgrading-event-names) | Keep full names as `text`. Use hash indexes for `TypeName` in the event store and, if enabled, the [outbox](../src/EventStoreCore.Postgres/README.md#upgrading-the-entity-outbox). |
| [SQL Server](../src/EventStoreCore.SqlServer/README.md#upgrading-event-names) | Keep names as `nvarchar(max)` for events and [outbox messages](../src/EventStoreCore.SqlServer/README.md#upgrading-the-entity-outbox). Check [checkpoint keys](../src/EventStoreCore.SqlServer/README.md#upgrading-checkpoint-names) and [scheduler keys](../src/EventStoreCore.SqlServer/README.md#upgrading-scheduler-names). Preserve rows, positions and pending claims. |
| [SQLite](../src/EventStoreCore.Sqlite/README.md) from beta.3 | Check the model and test a copy of the database file. Keep existing sequences and positions. |

Correct an unapplied beta migration that narrows or indexes long names
before applying it. If it has already run, leave migration history intact
and generate the next migration from that model.

## 3. Check only the features you use

- **Outbox with numeric stream upcasters on beta.3.** If the same logical
  name has old and new payload shapes, verify the last old outbox sequence
  across all tenants. Use [the legacy schema example](../README.md#upgrading-legacy-outbox-payloads)
  only for a known range. Mixed shapes with no reliable boundary require a
  data migration. Unchanged payloads need no rule.
- **Aggregate snapshots.** Existing versions advance even when your context
  defaults to `NoTracking`. Keep your current tracking setting. If a state
  stored provisional global sequences, increment just that state's
  `SchemaVersion` and use the default `Rebuild` behavior. Ordinary states
  need no version bump.
- **Both projection and subscription workers.** The projection worker owns
  eventual projections. Check any previously duplicated read model against
  the event log. Rebuild only affected views. Subscription-only hosts keep
  their existing adapter.
- **Subscription administration.** Use the worker's lock provider. Call
  pause, resume, retry, skip and replay outside that subscription's handler.
  SQL Server with MARS uses one event per transaction when savepoints are
  unavailable.

## 4. Deploy and verify

1. Back up the database and note the stream versions, consumer positions
   and pending jobs. Stop old workers and writers together before applying
   the reviewed migration. Regenerate compiled EF models if you use them.
2. Start the new writers together. Check one existing stream and append
   in a test tenant. Verify the next stream version and a new sequence.
3. Start workers. Check the next delivery and verify existing positions
   and scheduled jobs. No global reset or replay is needed for the upgrade.
   Investigate any known gaps from earlier runs separately.

For rollback, keep the old binaries and a tested database recovery plan.
Old indexes may reject names written by 1.1.0. Check downgrade scripts and
new writes before restoring an earlier version.
