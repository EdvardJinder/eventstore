# Daemon identities and filtering

Projection and subscription checkpoint identities are operational data. Assign explicit names to long-lived
registrations so moving or renaming a CLR type does not create a new checkpoint:

```csharp
builder.AddProjection<MyDbContext, OrdersProjection, OrderView>(
    ProjectionMode.Eventual,
    options =>
    {
        options.Name("orders");
        options.Handles<OrderCreated>();
        options.IncludeLogicalEventType("order_created");
        options.IncludeStreamType("orders");
        options.IncludeTenant(tenantId);
    });

builder.AddSubscription<OrderNotifications>(options =>
{
    options.Name = "order-notifications";
    options.IncludeLogicalEventType("order_created");
    options.IncludeStreamType("orders");
    options.UnknownEventPolicy = UnknownEventPolicy.Skip;
});
```

For compatibility, unnamed projections use the projection's full CLR type name and unnamed subscriptions use
the subscription's assembly-qualified CLR type name. Renaming, moving, or changing the assembly of an unnamed
handler therefore creates a new checkpoint and replays matching history.

To rename an existing registration without replaying it:

1. Stop every daemon instance.
2. Update the persisted `ProjectionName` or `SubscriptionAssemblyQualifiedName` checkpoint key, including every
   tenant-scoped row.
3. Configure the new explicit name in application startup.
4. Restart the daemons and verify status through the same logical name.

Logical names must be unique; duplicate registrations fail during configuration or daemon startup. The same
name is used for checkpoints, distributed locks, status APIs, logs, traces, and metrics.

Run stream subscription management operations outside the subscription's own handler.
Pause, resume, retry, skip and replay wait for the worker's lock for that name and checkpoint
scope, then check the current state before saving. Upgrade all workers and administrators to
use the same lock provider before relying on this ordering.

Entity-outbox subscriptions follow the same identity rule:

```csharp
services.AddOutboxSubscription<PublishOrders>(
    options => options.Name = "publish-orders");
```

Their checkpoints live in `OutboxSubscriptions`. Stop every outbox daemon and
update `SubscriptionAssemblyQualifiedName` before adopting a stable name for an
existing unnamed registration if replay is not desired.

Names compare ordinally. Ordinary subscriptions and projections preserve trailing spaces. Outbox
registration trims explicit names before duplicate detection. Use the resulting name for status and
replay operations. For example, outbox registrations named `pay` and `PAY` are distinct, but `pay `
would duplicate `pay`.

On SQL Server, each effective checkpoint name must fit in 500 UTF-16 code units, including any
assembly-qualified default name. Configure shorter stable names before starting the daemons.
See [upgrading checkpoint names](../src/EventStoreCore.SqlServer/README.md#upgrading-checkpoint-names)
for the required migration and guidance on existing collisions.

## Choosing the worker for eventual projections

When you register `AddProjectionDaemon<TDbContext>`, that daemon owns the context's eventual
projections regardless of registration order. Each uses its projection name and checkpoint for
processing, pause, resume and rebuild. Ordinary subscriptions continue to run through
`AddSubscriptionDaemon<TDbContext>`.

Hosts that use only the subscription daemon keep the legacy adapter and its assembly-qualified
subscription checkpoint. Use the same worker configuration on all instances processing a projection.
Before adding the projection daemon or upgrading a host that previously ran both workers:

1. Stop all workers for the projection. Check its read model against the event log.
2. Keep the projection checkpoint. The old adapter's subscription row remains in the database
   and may still appear in status listings. The projection daemon never adopts its position.
3. Rebuild the projection via `IProjectionManager.RebuildAsync` when switching from the adapter,
   or if the two workers may have applied the same events. Review any external side effects separately.
4. Restart with the same configuration on every instance and verify the projection's progress.

## Typed and filtered subscriptions

Implement `ISubscription<TEvent>` and register it with both type parameters to receive typed payloads without
losing `IEvent<TEvent>` metadata:

```csharp
builder.AddSubscription<OrderCreatedHandler, OrderCreated>(options =>
{
    options.Name = "order-created";
    options.IncludeTenant(tenantId);
});
```

Filters support logical event type, CLR type, stream type, stream ID, and tenant. Multiple values within one
category are ORed, while categories are ANDed. The daemon saves progress through filtered events even when
they end a batch or fill the entire batch. Replay uses the same filtering rules in both global and
tenant-scoped daemons.

For both stream and outbox subscriptions, `ReplayAsync(fromTimestamp: ...)` captures the current
head of the selected log or tenant. Replay starts at the first sequence through that head whose
timestamp is at or after the requested time. If none matches, the checkpoint moves to the captured
head. Commits beyond that boundary remain eligible for delivery.

Unmaterializable events fail and enter the normal retry flow by default. `Skip` advances the checkpoint,
`Quarantine` immediately dead-letters the checkpoint, and `HandleUnknown` invokes an application callback with
raw persisted metadata before advancing. Changing a logical event type registration does not break a logical
type filter as long as the persisted `TypeName` remains stable.

If a scoped handler's database changes fail to save, the checkpoint stays at the last successful or
intentionally skipped event. Automatic retries and `RetryFailedEventAsync` start with the failed event,
even when `CheckpointFrequency` is greater than one. External effects can repeat on retry, so make them
idempotent.

When upgrading, check for existing faults where `FailedEventSequence` is at or below `Sequence`.
An earlier version could advance past a failed save. Check the handler's effects before replaying from
the affected event. The daemon does not automatically rewind existing checkpoints.

Entity-outbox registrations support logical event type, CLR event type, tenant,
source entity type, and entity change-kind filters with the same OR-within and
AND-between behavior. They also support the same fail, skip, quarantine, and
custom unknown-event policies.

## Filtered projections

Projection filters support CLR event type, logical event type, stream type, stream ID, and tenant. Multiple
values within one category are ORed, while categories are ANDed. `Handles<T>` values form the CLR type
category, and `Ignores<T>` can exclude types from either `HandlesAll` or an explicit CLR allow-list.

Inline and eventual projections use the same matching rules. Eventual projections apply logical event,
stream type, stream ID, and tenant predicates in SQL before the batch limit. CLR checks remain
post-materialization so aliases and upcasters retain their normal behavior. Filtered events still advance the
checkpoint; when no more matching rows remain, the daemon advances through filtered rows at the captured log
head.

Persisted filters are evaluated before materialization, so excluded unknown events do not fail a projection.
Matching unknown events retain the existing policy: `HandlesAll` fails by default, `IgnoreUnknown` skips, and
an explicit `Handles<T>` allow-list skips an unresolvable CLR type because it cannot match that list.

An event is known when its logical name, alias, registered upcaster or stored CLR type resolves.
If schema conversion or deserialization then fails, even `IgnoreUnknown` and `Handles<T>` surface the
error. Inline projections abort `SaveChanges` or `SaveChangesAsync`. Eventual projections roll back the
entire batch and record `Faulted`, `LastError` and `FailedEventSequence`. The checkpoint stays at the
last committed position, which may be several events before the failure.

After correcting the registration, upcaster or serializer, call
`IProjectionManager.RetryFailedEventAsync` to replay from that checkpoint for an eventual projection.
An inline projection reads all matching streams before applying any changes to its snapshots. If other
interceptors have already changed tracked entities, use a fresh context for the retry.

### Skipping a failed event

`IProjectionManager.SkipFailedEventAsync` skips just the recorded failure. Under the projection lock it
replays matching events between the last committed position and the failure, using the same tenant scope,
filters, upcasters and projection handler as the daemon. The replay and the position change commit together.
For example, if event 2 fails in a batch of 1, 2 and 3, the skip applies event 1 and advances to 2. The daemon
then resumes with event 3. If replaying event 1 fails, the original fault and position remain available for retry.

Earlier versions could miss valid events before a skipped event or silently advance past a known event that
failed to load. Upgrading does not rewind those checkpoints. Check the affected read models against the
event log and rebuild them if needed.

### Rebuilding an eventual projection

A manual `RebuildAsync` and an automatic version change both wrap the checkpoint reset and `ClearAsync` in
one database transaction. Use the supplied projection context for all data changes. A failed or canceled
clear leaves the previous read model, version, status and rebuild timestamps in place. A manual call
propagates the error. An existing `Active` status still describes the previous generation. Call
`RebuildAsync` again explicitly after fixing the failure. An automatic rebuild retries on the next poll while
the versions differ. Once the reset commits, the daemon replays from the new checkpoint, including after
a restart.

Manual rebuild and skip operations run in their own DI scopes. Keep projection work deterministic.
A rollback cannot undo calls to external systems. Rebuilds clear the entire projection and reset
all tenant checkpoints when per-tenant processing is enabled. The daemon defers new tenants discovered
during a rebuild until a later poll. It releases the discovery lock before taking any tenant locks, so
normal processing of separate tenants can continue in parallel. Upgrade all workers before running a rebuild
while new tenants are arriving. Automatic rebuilds require global checkpoints.

## Telemetry and time

Daemons use the DI-provided `TimeProvider` when available, falling back to `TimeProvider.System`. They publish
activities and metrics under `EventStoreCore.Daemons`, including batch duration, processed and failed events,
retries, checkpoint lag, and lock contention. Register one or more `IDaemonFaultObserver` implementations to
receive structured projection fault and subscription fault/dead-letter transitions.

Entity-outbox dispatch uses the same diagnostic sources with daemon kind
`outbox-subscription`.
