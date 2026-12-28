# Public API policy

The 1.1 release line preserves the public source and binary contracts published in 1.0.1.
Add new capabilities through overloads, separate interfaces or default interface
implementations. Reserve removals and incompatible signature changes for a major release.

## Supported extension points

The supported contracts are deliberately concentrated in these areas:

- `EventStoreCore.Abstractions`: events and common envelopes, typed and untyped streams, event stores, global event-log reads, projections, inline event handlers, subscriptions, entity-outbox subscriptions, checkpoint scopes, optimistic-concurrency expectations, and their management DTOs.
- `EventStoreCore`: dependency-injection and EF Core builder interfaces and extension methods, projection and subscription options, snapshot configuration, event type registration, projection context helpers, and public operational exceptions.
- `EventStoreCore.Postgres`, `EventStoreCore.SqlServer`, and `EventStoreCore.Sqlite`: provider-specific `ModelBuilder.UseEventStore` and `ModelBuilder.UseEntityOutbox` extensions.
- `EventStoreCore.CloudEvents`, `EventStoreCore.EventGrid`, and `EventStoreCore.MassTransit`: transport registration, transformation options, and transport subscription contracts.
- `EventStoreCore.Scheduling`, `EventStoreCore.Hangfire`, `EventStoreCore.Quartz`, and `EventStoreCore.TickerQ`: scheduler builders and provider-specific action registration.
- `EventStoreCore.Endpoints` and `EventStoreCore.SDK`: admin endpoint registration and its client contract.
- `EventStoreCore.Testing`: behavior-test base classes intended for application test projects.

For new code, use the interfaces, builders and provider extensions above. Types
published in 1.0.1 remain public even when they expose EF implementation details.
Keep new implementation types internal where possible.

## API review

During pack, the .NET SDK compares the ten previously shipped packages with
their NuGet 1.0.1 assemblies. The version and package list live in
`Directory.Build.props`. The separate `eng/PublicApiBaseline.txt` records
documented symbols in the current release, including new packages.

1. Add a behavior or compile-time contract test for the new API.
2. Pack the solution, review the affected API, and run `eng/Validate-Packages.ps1 <package-directory> -UpdateBaseline` when the change is intentional.
3. Run `eng/Validate-Packages.ps1 <package-directory>` and
   `eng/Test-Compatibility.ps1 <package-directory>` against a fresh output directory.
   The latter runs a 1.0.1 consumer, rebuilds it against the candidate, then runs the
   original consumer DLL with the candidate's dependency graph.

## Upgrading from 1.0.1

Upgrade the EventStoreCore packages together. API compatibility does not eliminate
the application-owned EF migration. Review the [database upgrade steps](../README.md#migration-steps-for-existing-databases)
and the [checkpoint ordering requirements](../README.md#checkpoint-ordering-upgrade).

- `IEventStoreEndpointsClient` retains its DTO lookups. The same registration
  provides `IEventStoreAdminClient` for `*ResponseAsync` lookups and entity-outbox
  management. See the [SDK examples](../src/EventStoreCore.SDK/README.md).
- The one-argument custom CloudEvent mapping preserves the transform's ID.
  Supply `preserveCloudEventId: false` to use the EventStore ID.
- Existing scoped subscriptions continue to receive the original three-argument
  handler call. Daemons pass the active scope to implementations that support it.
  `SubscriptionOptions` remains in the global namespace as published in 1.0.1.
- Older custom stores and builders can keep their existing implementations.
  Unsupported bounded reads, stable projection names, schema upcasters and
  configured or typed subscriptions raise `NotSupportedException` when requested.
- `IEvent<T>` and `IOutboxEvent<T>` now share `IEventEnvelope<T>`, and
  `IInlineEventHandler<T>` plus the Core inline-handler builder add
  same-`DbContext` transactional reactions without changing subscription
  delivery semantics.

- `IEventStore.AppendAsync(AppendOperation)` adds a backwards-compatible
  default contract for compact append results. EventStoreCore's EF
  implementation overrides it with caller-supplied event-ID retry recovery.
- `EventToAppend` can carry a caller-supplied event ID, and
  `EventAppendExtensions.WithEventId` composes with `WithMetadata`.
- `AppendResult`, `AppendedEventInfo`, and
  `EventStoreIdempotencyConflictException` expose committed write identity and
  conflicting event-ID reuse without exposing EF persistence types.
- `IReadOnlyStream<T>` now inherits `IReadOnlyStream`, and `IStream<T>` now inherits both `IReadOnlyStream<T>` and `IStream`.
- Typed streams retain their original members for explicit implementations and compiled
  callers. Legacy streams default to an empty stream type and `Guid.Empty` tenant.
- `ProjectionVersionAttribute` takes precedence over the concrete
  `ProjectionOptions.Version(int)` fallback. The default is version 1. The
  original `IsHandeled` spelling remains available for existing callers.
- Projection options expose composable logical event type, stream type, stream ID, and tenant filters alongside the existing CLR event-type handling API.
- Existing EF rows, `db.Events`, event constructors and materialization helpers remain accessible.
- `DbOutboxMessage` and `DbOutboxSubscription` remain public for backwards
  compatibility.
- Official relational provider packages are versioned with Core and configure
  its internal EF model directly. Third-party provider packages are not a
  supported extension point.
- The generated `Events.Sequence` is the relational event primary key. Stream-version concurrency remains enforced by a unique `(StreamId, StreamType, TenantId, Version)` index.
- EventStoreCore packages remain `net10.0`-only because their EF Core 10 dependency graph exposes only `net10.0` assets.

## Snapshot state and global ordering

The database assigns `IEvent.Sequence` and `IEvent.Metadata.GlobalSequence`
when saving. An event being appended still reports zero. If a snapshot reads
that provisional value, only the previously persisted prefix is eligible for
storage. The first snapshot may therefore be deferred. A typed read replays
the remaining events with their assigned sequences. States that do not use
these fields keep their normal snapshot intervals.

Keep `IState.Apply` deterministic and free of side effects. It can run again
when building a snapshot from the persisted prefix. If older snapshots used
either sequence field, increment the affected state's `SchemaVersion` with
`SnapshotSchemaMismatchBehavior.Rebuild` to rebuild from the event log.

## Verify release metadata locally

Use the same version for compilation and packing. The SDK sets the product version
(including source revision) and the numeric file version from this value.
AssemblyVersion remains 1.0.0.0 so persisted type names keep resolving.

```sh
version=1.1.0
dotnet build EventStoreCore.slnx -c Release -p:Version="$version" -p:GeneratePackageOnBuild=false
dotnet pack EventStoreCore.slnx -c Release --no-build -p:Version="$version" -p:GeneratePackageOnBuild=false -o artifacts/packages
pwsh -NoProfile -File ./eng/Validate-Packages.ps1 artifacts/packages
```

Use a fresh output directory for each version. The package check rejects mismatched
DLL metadata, including a version passed only to pack after an earlier build.
