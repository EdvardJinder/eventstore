# EventStoreCore

[Upgrading from 1.0.1 or 1.0.2-beta.3? Follow the 1.1.0 upgrade guide.](docs/upgrading-to-1.1.md)

## Install

```bash
dotnet add package EventStoreCore
dotnet add package EventStoreCore.Postgres
# or EventStoreCore.SqlServer / EventStoreCore.Sqlite
dotnet add package EventStoreCore.Hangfire
# or EventStoreCore.Quartz
# or EventStoreCore.TickerQ
# plus a TickerQ persistence package such as TickerQ.EntityFrameworkCore for durable jobs
```


## Quick start

```csharp
using EventStoreCore;
using EventStoreCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

public sealed class MyEventStoreDbContext : DbContext
{
    public MyEventStoreDbContext(DbContextOptions<MyEventStoreDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.UseEventStore();
    }
}

var services = new ServiceCollection();

services.AddDbContext<MyEventStoreDbContext>(options =>
    options.UseNpgsql(connectionString));

services.AddEventStore(builder =>
{
    builder.ExistingDbContext<MyEventStoreDbContext>();
    builder.AddProjection<MyEventStoreDbContext, MyProjection, MySnapshot>(
        ProjectionMode.Inline,
        options => options.Handles<MyEvent>());
});
```

Projection and subscription daemons require an `IDistributedLockProvider`. Register any implementation (Redis, SQL Server, Postgres, etc.) in DI.

## EF entity outbox

Entity outbox capture lets ordinary EF entities emit domain or integration events without making those entities event-sourced. The entity change and its outbox rows are persisted by the same `SaveChanges` transaction.

Configure only the outbox model when the context does not host EventStoreCore streams:

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.UseEntityOutbox();
    }
}
```

When the same context also hosts EventStoreCore streams, call both `UseEventStore()` and `UseEntityOutbox()`.
Only `UseEntityOutbox()` adds the outbox tables. The event store has its own migration requirements.

Register capture rules independently of `AddEventStore`:

```csharp
services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString));

services.AddEntityOutbox<AppDbContext>(outbox =>
{
    outbox.AddEvent<OrderCreated>("order_created");

    outbox.For<Order>()
        .TenantId(order => order.TenantId)
        .On(change => change
            .Added(entry => new OrderCreated(entry.Entity.Id))
            .Modified(entry => entry.IsModified(order => order.Status)
                ? new OrderStatusChanged(
                    entry.Entity.Id,
                    entry.Original(order => order.Status),
                    entry.Current(order => order.Status))
                : null)
            .Deleted(entry =>
            [
                new OrderDeleted(entry.Entity.Id),
                new OrderAuditRecorded(entry.Entity.Id, "deleted")
            ]));
});
```

`Added`, `Modified`, and `Deleted` each have single-event and collection overloads. Return `null` from the single-event overload or `[]` from the collection overload when the change should not emit an event. Factories run synchronously before EF sends database commands, and exceptions abort `SaveChanges`.

Outbox payloads must use values that are stable before `SaveChanges`. Client-generated identifiers work naturally. Database-generated keys and other store-generated values are not available to the atomic capture callback.

Read explicitly through `IOutboxReader`, or register independently checkpointed at-least-once subscriptions and the optional daemon:

```csharp
services.AddOutboxSubscription<PublishOrderEvents>(
    options => options.Name = "publish-order-events");
services.AddEntityOutboxDaemon<AppDbContext>();

public sealed class PublishOrderEvents : IOutboxSubscription
{
    public Task Handle(IOutboxEvent @event, CancellationToken ct)
    {
        // Publish idempotently; use event.Id as the deduplication key.
        return Task.CompletedTask;
    }
}
```

Modules can call `AddEntityOutbox<AppDbContext>` separately for different entity types in either order. The calls install one capture interceptor for that context. Keep all rules for a given entity in one call. A second call for the same entity and context throws `InvalidOperationException` during registration. Within a call, repeated `For<TEntity>()` calls share the same builder and each registered factory runs once per matching change.

Capture rules and JSON options are scoped to the context type. JSON settings accumulate in registration order, so configure shared settings in one place. The default `IOutboxReader` registration still refers to the first registered context.

You can call `AddEntityOutbox` before or after `AddEventStore`. They share event names, aliases and upcasters. When both register the same CLR type and logical name, the event store sets the stream schema version. Stream reads, global log reads and projections use the same schema upcasters in either order.

Outbox rows have no numeric schema version. Use an alias for an old name with the same payload shape, or a distinct logical name and a name-based upcaster for an older shape.

### Upgrading legacy outbox payloads

**Upgrading from 1.0.2-beta.3.** If the application relied on a numeric stream upcaster for outbox messages, stop the old writers and check persisted payloads before starting the new dispatcher. Reading an old `{"Title":"stored-value"}` payload directly as `Work(string Name)` can yield a null `Name` while the subscription advances.

If all `work` rows through outbox sequence 42 are version 1 and every later row uses the current format, explicitly reuse the stream upcasters for that range. Replace 42 with the verified boundary for this database.

```csharp
services.AddEventStore(store =>
{
    store.ExistingDbContext<AppDbContext>();
    store.AddEvent<Work>("work", 2, e => e.AddUpcaster(1, 2, json =>
    {
        var title = System.Text.Json.Nodes.JsonNode.Parse(json)?["Title"]?.GetValue<string>()
            ?? throw new FormatException("Missing work title.");
        return System.Text.Json.JsonSerializer.Serialize(new Work(title));
    }));
});

services.AddEntityOutbox<AppDbContext>(outbox =>
    outbox.UseLegacySchema("work", throughSequence: 42, schemaVersion: 1));
```

The inclusive boundary applies to the canonical name (case-insensitive) across all tenants of this context. It leaves aliases, other names, later messages and writes unchanged. The reader and dispatcher convert in memory. Keep the rule while historical rows may be read or replayed. Identical rules compose across modules. Conflicting rules fail during registration. The reader requires a registered canonical name with a newer stream schema version.

Missing or failing upcasters stop delivery at the affected message, including under `Skip` and `Custom` unknown-event policies. `Quarantine` dead-letters the subscription at that message. If formats are interleaved or you cannot verify a boundary, migrate the payloads with application-specific logic before dispatching. The library never guesses a version from the JSON.

If a factory throws or EF reports a failed or canceled save, capture detaches its own pending messages and leaves application changes and manually added messages tracked. EventStoreCore also restores the context's original `AutoTransactionBehavior` if it changed that setting for sequence ordering.

Retrying `SaveChanges` or `SaveChangesAsync` on that context evaluates the rules again against the current changes. Keep factories free of external side effects because they can run again. If a later `SavingChanges` interceptor throws before EF starts reporting failures, outbox capture discards its pending messages at the start of the next save.

Transport packages provide adapters over the same outbox subscription pipeline. For example:

```csharp
services.AddMassTransitOutboxSubscription(options =>
{
    options.AddEvent<OrderCreated, OrderCreatedMessage>(e =>
        new OrderCreatedMessage(e.Data.OrderId, e.Id));
});

services.AddEventGridOutboxSubscription(options =>
{
    options.MapEvent<OrderCreated>(
        "com.example.order.created",
        "urn:example:orders",
        e => e.SourceEntityKey);
});
```

The CloudEvents package also exposes `AddCloudEventOutboxSubscription<TPublisher>` for custom
`ICloudEventSubscription` publishers. Adapter mappings receive `IOutboxEvent<T>`, including the
stable outbox ID, tenant, sequence, source-entity metadata, and change kind.

Strongly typed subscriptions and filters use the registration options:

```csharp
services.AddOutboxSubscription<PublishOrderEvents, OrderCreated>(options =>
{
    options.Name = "publish-order-events";
    options.IncludeTenant(tenantId);
    options.IncludeSourceEntity<Order>();
    options.IncludeChangeKind(EntityChangeKind.Added);
    options.IncludeLogicalEventType("order_created");
});

public sealed class PublishOrderEvents : IOutboxSubscription<OrderCreated>
{
    public Task Handle(IOutboxEvent<OrderCreated> @event, CancellationToken ct)
    {
        // The envelope retains its outbox ID, sequence, tenant, entity key, and change kind.
        return Task.CompletedTask;
    }
}
```

Multiple values in one filter category are ORed and categories are ANDed.
Filtered events still advance the subscription checkpoint. Handlers are resolved
from a dependency-injection scope for each processed batch, so they may depend on
scoped services.

Unmaterializable events fail and enter the retry flow by default. Set
`UnknownEventPolicy` to `Skip` to advance, `Quarantine` to dead-letter
immediately, or call `HandleUnknown` to inspect the raw persisted event before
advancing.

Each outbox subscription has its own checkpoint, retry state, and distributed lock. One failed destination does not block another. Successfully consumed rows are retained for audit and replay; `IOutboxReader.CleanupAsync` deletes only through the slowest persisted subscription checkpoint. Stream subscriptions and entity-outbox subscriptions are separate logs and have no combined ordering.

`DaemonHealthMonitor.CheckHealth` reports a separate entry per context type, daemon kind,
logical name and checkpoint scope. Use `DbContextName` and `TenantId` to distinguish entries
with the same `Identity`. A global checkpoint has a null tenant ID. A failure remains unhealthy
until that checkpoint recovers or is explicitly paused. Workers report persisted faults when
they poll after a restart. The monitor only knows about checkpoints observed in this process.


The PostgreSQL and SQL Server integrations serialize generated event and outbox
sequence allocation with a transaction-scoped database lock. The lock is held
through commit, so a subscription checkpoint cannot pass an uncommitted lower
sequence that becomes visible later. This applies when the context is registered
through `ExistingDbContext<TDbContext>()` or `AddEntityOutbox<TDbContext>()`;
direct SQL and separately constructed EF options must participate in the same
provider lock contract.

Cleanup returns without deleting rows while any registered subscription has not
created its first checkpoint, preventing a newly added destination from losing
events before its daemon initializes.

Use an explicit stable name for long-lived subscriptions. The name is used by
checkpoints, distributed locks, logs, management APIs, and admin endpoints.
Without one, the assembly-qualified subscription type name is used for
compatibility, so renaming or moving the type creates a new checkpoint.

Resolve `IOutboxSubscriptionManager` to inspect and recover subscriptions:

```csharp
var status = await manager.GetStatusAsync("publish-order-events", ct);
var failed = await manager.GetFailedEventAsync("publish-order-events", ct);

await manager.RetryFailedEventAsync("publish-order-events", ct);
await manager.SkipFailedEventAsync("publish-order-events", ct);
await manager.PauseAsync("publish-order-events", ct);
await manager.ResumeAsync("publish-order-events", ct);
await manager.ReplayAsync("publish-order-events", startSequence: 42, ct: ct);
```

All operations have tenant-scoped overloads. The admin endpoint package exposes
the same operations under `/outbox-subscriptions`. To adopt a stable name for an
existing unnamed subscription without replaying it, stop every daemon instance,
update `OutboxSubscriptions.SubscriptionAssemblyQualifiedName`, deploy the
explicit name, and then restart the daemon.

The dispatcher records activities and metrics under `EventStoreCore.Daemons`
with daemon kind `outbox-subscription`, publishes `IDaemonFaultObserver`
notifications, and participates in `DaemonHealthMonitor`. It does not keep a
database transaction open while invoking a handler. Checkpoints are persisted
after successful delivery, so a crash between delivery and checkpointing can
redeliver the event and handlers must remain idempotent.

Add an application migration for `OutboxMessages` and `OutboxSubscriptions` after
enabling the feature. If you already use the beta outbox, generate and apply a
migration for the new `OutboxMessages.TypeName` index before registering long
event names. See the [PostgreSQL](src/EventStoreCore.Postgres/README.md#upgrading-the-entity-outbox)
and [SQL Server](src/EventStoreCore.SqlServer/README.md#upgrading-the-entity-outbox)
upgrade notes. SQLite keeps its existing index.

### Multiple outbox contexts

Register `AddEntityOutbox<TDbContext>` for each context and
`AddEntityOutboxDaemon<TDbContext>` for each outbox you want to dispatch.
Each daemon uses its own context's reader, JSON settings and checkpoint table.
With separate databases, the same subscription can advance independently in
each database. Subscription registrations, daemon options and the distributed
lock provider are shared. Matching subscription names and checkpoint scopes
use the same lock, so one batch can delay another.

The default `IOutboxReader` uses the first registered outbox context. The
default `IOutboxSubscriptionManager` and built-in admin endpoints use the
first registered outbox daemon's context. To manage a specific dispatcher,
resolve its scoped manager.

```csharp
await using var scope = serviceProvider.CreateAsyncScope();
var billing = scope.ServiceProvider.GetRequiredService<EntityOutboxManager<BillingDbContext>>();
var reports = scope.ServiceProvider.GetRequiredService<EntityOutboxManager<ReportsDbContext>>();

await billing.PauseAsync("deliver", ct);
await reports.ReplayAsync("deliver", startSequence: 1, ct: ct);
```

## Inline domain event handlers

Inline handlers are for module-local reactions that must commit atomically with
an event. They can handle events appended to EventStoreCore streams, events
captured from ordinary EF entities, or both:

```csharp
services.AddInlineEventHandlers<AppDbContext>(handlers =>
{
    handlers.Add<ReserveInventory, OrderPlaced>(options =>
    {
        options.Order = 10;
        options.Sources = InlineEventSource.Stream;
    });
});

public sealed class ReserveInventory(AppDbContext dbContext)
    : IInlineEventHandler<OrderPlaced>
{
    public Task Handle(IEventEnvelope<OrderPlaced> @event, CancellationToken ct)
    {
        dbContext.InventoryReservations.Add(
            new InventoryReservation(@event.Data.OrderId));
        return Task.CompletedTask;
    }
}
```

Handlers are scoped and receive the same `DbContext` instance whose
`SaveChanges` triggered dispatch. They run sequentially by `Order`, then by
registration order. Exceptions and cancellation abort the outer save. Both
`SaveChanges` and `SaveChangesAsync` are supported, though asynchronous saves
are preferred.

`IEventEnvelope<T>` exposes the identity, payload, timestamp, and tenant shared
by both sources. The concrete envelope remains `IEvent<T>` for a stream event or
`IOutboxEvent<T>` for an entity event, so handlers can inspect source-specific
metadata when needed. Database-generated sequence values are still zero before
the save commits.

Entity capture continues past factories that return no events. If a handler
changes a previously captured entity, its factories run again in a later
dispatch wave. Unchanged events keep their IDs and are dispatched once. A
changed payload triggers a new inline call, so handlers can observe intermediate
values. Only the final events for entities still pending are written to the
outbox. The default limit is 1,000 handled envelopes per save and can be
changed with `handlers.MaxDispatchCount`.

If dispatch fails or is canceled, generated messages are discarded. EF still
tracks application changes, including changes made by handlers. Check those
changes before retrying with the same context. A retry runs handlers again for
the current changes.

When two `AppendAsync` calls race, both can run inline handlers before the
database determines the winner. On a stream write conflict the losing append
discards its tracked inserts and restores edits and deletes before returning
an already-committed result or reporting the conflict. Changes pending before
the append remain available for the caller's next save.

Keep inline work inside the tracked state of the same context. Handlers must not
call `SaveChanges`, append another stream, execute direct SQL, publish messages,
make network calls, or use a separate context. Use `ISubscription<T>` or
`IOutboxSubscription<T>` for durable post-commit work and all external or
cross-module side effects.

## Inline projection contract

Inline projections run inside the same `DbContext` scope and `SaveChanges` transaction that appends events. If an inline projection throws, the append is rolled back with it.

Inline projections should therefore be:

- Deterministic: the same event history should always produce the same snapshot state.
- Idempotent: reprocessing the same event should not produce duplicate side effects.
- Local: treat inline execution as part of persistence, not as a place for remote I/O.

### Pure vs Advanced

`Pure` inline projections only mutate their snapshot from event data. This is the safest default and the easiest mode to reason about.

`Advanced` inline projections may use the projection context and shared EF Core scope to update additional local state in the same transaction. Keep that work inside the database boundary and make it idempotent.

Avoid network calls, message publishing, HTTP requests, and other remote side effects in inline projections. Inline projections can be retried, rolled back, or skipped during rebuild flows, so external side effects belong in subscriptions or eventual projections instead.

Daemon checkpoint writes and projection updates use tracked entities even when the application
defaults to `NoTracking` or `NoTrackingWithIdentityResolution`. The context's default is unchanged.
Queries in your own handlers still follow your configuration. Use `AsTracking()` when modifying
entities loaded by those queries.

Subscriptions and eventual projections are at-least-once. Consumers should use `EventId` as a stable deduplication key when replay or retry can redeliver an event.

## Projection filtering

Projection registrations can combine CLR event types with logical event type, stream type, stream ID, and
tenant filters:

```csharp
builder.AddProjection<MyEventStoreDbContext, OrdersProjection, OrderView>(
    ProjectionMode.Eventual,
    options =>
    {
        options.Name("north-region-orders");
        options.Handles<OrderCreated>();
        options.Handles<OrderUpdated>();
        options.IncludeLogicalEventType("order_created");
        options.IncludeLogicalEventType("order_updated");
        options.IncludeStreamType("orders");
        options.IncludeTenant(northRegionTenantId);
    });
```

Multiple values within one category are ORed, while categories are ANDed. `Handles<T>` registrations form
the CLR event-type category; `Ignores<T>` still excludes a CLR type. The same rules apply to inline and
eventual projections. Persisted filters run in the eventual projection database query before the daemon batch
limit; CLR type checks run after materialization. Filtered events advance projection checkpoints, including
filtered events after the last matching event.

Unknown events excluded by a persisted filter are not materialized. A matching unknown event fails a
`HandlesAll` projection by default. `IgnoreUnknown` explicitly skips it, while a projection using
`Handles<T>` continues to skip unresolvable CLR types because they cannot match its CLR allow-list.
Neither option hides upcasting or deserialization failures for a known event. Such a failure aborts an
inline save. An eventual projection rolls back its batch, records the failing sequence and enters
`Faulted` at the last committed checkpoint. See [projection recovery](docs/daemon-identities-and-filtering.md#filtered-projections).

## Workflow orchestration

Use a subscription for a single action such as publishing an order approval.
When fulfillment must wait for stock, handle a deadline and release a reservation
on cancellation, a subscription can start an external workflow. See
[Starting workflows from subscriptions](docs/workflow-handoff.md) for tested
Temporal and Durable Task examples, a comparison with MassTransit, and how to
handle retries and replay.

## Durable scheduled work

Use scheduler-backed subscriptions for durable delayed work. Keep scheduling out of inline projections: delayed jobs are external side effects and belong in the at-least-once subscription pipeline.

### Shared contract

EventStoreCore integrates with schedulers at the subscription boundary. It does not try to normalize Hangfire, Quartz, and TickerQ into a lowest-common-denominator trigger model.

- Scheduling actions run through regular subscriptions, so event delivery is at-least-once.
- Completed provider actions are skipped on replay for the same provider, registration name, tenant ID, and EventStore `EventId`.
- The action receives the provider-native scheduler object plus a scoped service provider, and owns scheduling, cancellation, replacement, trigger configuration, and job payload conventions.
- With `ExistingDbContext<TDbContext>()`, EventStoreCore persists claims in `SchedulerEventApplications`. Without persistent storage, claims last only for the lifetime of the service provider.
- After a restart, a pending claim stops the batch before that event. The daemon saves earlier progress and releases the subscription lock. Later polls skip actions already completed for that event and can take over unfinished claims after five minutes. Waiting does not count toward the retry limit.
- On [SQLite](src/EventStoreCore.Sqlite/README.md#scheduled-work), scheduler subscriptions save checkpoints independently so a claim can commit on a separate connection before the action runs.
- A crash after submitting a job but before recording completion can repeat the action. Make scheduling and job execution idempotent and re-check current stream state before acting.

The checkpoint fix itself requires no schema migration. SQL Server applications
upgrading from the beta need a separate [scheduler name migration](src/EventStoreCore.SqlServer/README.md#upgrading-scheduler-names).
If an earlier version already advanced past an unfinished action, inspect the scheduler for existing jobs before replaying the subscription from a checkpoint before the affected event. The daemon does not rewind existing checkpoints automatically.

### Guidance

- Give long-lived actions an explicit stable registration name, for example `payment-timeout`.
- Unnamed actions use a type-derived registration name and are best treated as development convenience; explicit names are safer for production replay identity.
- Use provider-native stable identities for logical schedules, such as Hangfire job ids you store yourself, Quartz `JobKey`/`TriggerKey`, or TickerQ entity fields.
- Use the provider's native replace/cancel APIs inside the action when a later event should update earlier scheduled work.
- Include the source `EventId` in provider job payloads when audit trails or downstream dedupe matter.
- Keep the actual job body idempotent and re-check current stream state before emitting new events or commands.

### Support matrix

| Provider | Status | Application-owned setup | Notes |
|---|---|---|---|
| Hangfire | Supported | Hangfire storage and server lifetime | Actions receive `IBackgroundJobClient`. |
| Quartz | Supported | Quartz scheduler storage and hosted service lifetime | Actions receive Quartz `IScheduler`. |
| TickerQ | Supported | TickerQ host startup plus a persistence package for durability | Actions receive `ITimeTickerManager<TimeTickerEntity>`. |

### Hangfire

Applications remain responsible for configuring Hangfire storage and server lifetime.

```csharp
using EventStoreCore;
using EventStoreCore.Hangfire;
using EventStoreCore.Postgres;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Medallion.Threading.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

public sealed record PaymentTimeoutArgs(Guid OrderId, Guid SourceEventId);

public sealed class OrderPlaced
{
    public Guid OrderId { get; init; }
}

public sealed class PaymentDeadlineChanged
{
    public Guid OrderId { get; init; }
}

public sealed class PaymentCaptured
{
    public Guid OrderId { get; init; }
}

public sealed class PaymentTimeoutJob(MyEventStoreDbContext dbContext)
{
    public async Task ExecuteAsync(PaymentTimeoutArgs args, CancellationToken ct)
    {
        var stream = await dbContext.Streams.FetchForWritingAsync<OrderState>(args.OrderId, ct);

        // Re-check current business state before acting. The scheduled job may fire
        // after newer events have already resolved the timeout.
        if (stream is null || stream.State.IsPaid)
        {
            return;
        }

        stream.Append([new PaymentExpired { OrderId = args.OrderId }]);

        await dbContext.SaveChangesAsync(ct);
    }
}

var services = new ServiceCollection();

services.AddDbContext<MyEventStoreDbContext>(options =>
    options.UseNpgsql(connectionString));

services.AddHangfire(config => config.UsePostgreSqlStorage(connectionString));
services.AddSingleton<IDistributedLockProvider>(
    _ => new PostgresDistributedSynchronizationProvider(connectionString));

services.AddEventStore(builder =>
{
    builder.ExistingDbContext<MyEventStoreDbContext>();
    builder.AddSubscriptionDaemon<MyEventStoreDbContext>();

    builder.AddScheduler(s =>
    {
        s.UsingHangfire();

        s.On<OrderPlaced>().Hangfire("payment-timeout", (e, client, sp, ct) =>
        {
            client.Create(
                Job.FromExpression<PaymentTimeoutJob>(
                    job => job.ExecuteAsync(new PaymentTimeoutArgs(e.Data.OrderId, e.Id), CancellationToken.None)),
                new ScheduledState(TimeSpan.FromMinutes(15)));
            return ValueTask.CompletedTask;
        });
    });
});
```

### Quartz

Applications remain responsible for configuring Quartz storage and hosted service lifetime.

```csharp
using EventStoreCore;
using EventStoreCore.Postgres;
using EventStoreCore.Quartz;
using Medallion.Threading.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Quartz;

public sealed record PaymentTimeoutArgs(Guid OrderId, Guid SourceEventId);

services.AddDbContext<MyEventStoreDbContext>(options =>
    options.UseNpgsql(connectionString));

services.AddQuartz();
services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);
services.AddSingleton<IDistributedLockProvider>(
    _ => new PostgresDistributedSynchronizationProvider(connectionString));

services.AddEventStore(builder =>
{
    builder.ExistingDbContext<MyEventStoreDbContext>();
    builder.AddSubscriptionDaemon<MyEventStoreDbContext>();

    builder.AddScheduler(s =>
    {
        s.UsingQuartz();

        s.On<OrderPlaced>().Quartz("payment-timeout", async (e, scheduler, sp, ct) =>
        {
            var jobKey = new JobKey($"payment-timeout:{e.Data.OrderId}", "payments");
            var triggerKey = new TriggerKey($"payment-timeout:{e.Data.OrderId}", "payments");

            if (await scheduler.CheckExists(jobKey, ct))
            {
                await scheduler.DeleteJob(jobKey, ct);
            }

            var job = JobBuilder.Create<PaymentTimeoutQuartzJob>()
                .WithIdentity(jobKey)
                .UsingJobData("order-id", e.Data.OrderId.ToString("D"))
                .UsingJobData("source-event-id", e.Id.ToString("D"))
                .Build();

            var trigger = TriggerBuilder.Create()
                .WithIdentity(triggerKey)
                .ForJob(job)
                .StartAt(DateBuilder.FutureDate(15, IntervalUnit.Minute))
                .Build();

            await scheduler.ScheduleJob(job, trigger, ct);
        });
    });
});
```

### TickerQ

TickerQ uses in-memory storage by default. For durable delayed work, applications must configure a persistence package such as `TickerQ.EntityFrameworkCore` or Redis-backed storage, in addition to TickerQ host startup behavior.

```csharp
using EventStoreCore;
using EventStoreCore.Postgres;
using EventStoreCore.TickerQ;
using Medallion.Threading.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TickerQ.DependencyInjection;
using TickerQ.EntityFrameworkCore.DependencyInjection;
using TickerQ.Utilities.Entities;

public sealed record PaymentTimeoutArgs(Guid OrderId, Guid SourceEventId);

services.AddDbContext<MyEventStoreDbContext>(options =>
    options.UseNpgsql(connectionString));

services.AddTickerQ(options =>
{
    options.AddOperationalStore(ef =>
    {
        ef.UseTickerQDbContext(db => db.UseNpgsql(connectionString));
    });
});
services.AddSingleton<IDistributedLockProvider>(
    _ => new PostgresDistributedSynchronizationProvider(connectionString));

services.AddEventStore(builder =>
{
    builder.ExistingDbContext<MyEventStoreDbContext>();
    builder.AddSubscriptionDaemon<MyEventStoreDbContext>();

    builder.AddScheduler(s =>
    {
        s.UsingTickerQ();

        s.On<OrderPlaced>().TickerQ("payment-timeout", async (e, manager, sp, ct) =>
        {
            await manager.AddAsync(new TimeTickerEntity
            {
                Function = "PaymentTimeout",
                Description = $"payment-timeout:{e.Data.OrderId}",
                ExecutionTime = DateTime.UtcNow.AddMinutes(15)
            }, ct);
        });
    });
});
```

## Tenant-scoped checkpoints

Streams and events include `TenantId`. By default, subscription and projection daemons use global checkpoints for backwards compatibility: one checkpoint row tracks progress across all tenants.

Use tenant-scoped checkpoints when a poison event, pause, retry, skip, or replay in one tenant should not affect other tenants:

```csharp
using EventStoreCore.Abstractions;

services.AddEventStore(builder =>
{
    builder.ExistingDbContext<MyEventStoreDbContext>();

    builder.AddSubscriptionDaemon<MyEventStoreDbContext>(
        _ => distributedLockProvider,
        options => options.CheckpointScope = CheckpointScope.Tenant);

    builder.AddProjectionDaemon<MyEventStoreDbContext>(
        _ => distributedLockProvider,
        options =>
        {
            options.CheckpointScope = CheckpointScope.Tenant;
            options.AutoRebuildOnVersionChange = false;
        });
});
```

Global checkpoint rows use `CheckpointScope.Global`. Tenant checkpoint rows use `CheckpointScope.Tenant` plus the event `TenantId`, including `Guid.Empty` for the default tenant. The admin endpoints accept an optional `tenantId` query parameter for tenant-scoped status and operations, for example `POST /subscriptions/{name}/retry?tenantId={tenantId}`.

Tenant-scoped checkpoints isolate daemon progress and failure state; they do not automatically make projection snapshots tenant-isolated. If multiple tenants can use the same stream id, include tenant id in the projection key or snapshot key.

Projection rebuild remains global because `IProjection<TSnapshot>.ClearAsync` has no tenant parameter. Tenant-scoped projection checkpoints therefore do not support automatic version-change rebuilds; disable `AutoRebuildOnVersionChange` when using tenant-scoped projection checkpoints and run global rebuilds intentionally.

### Migration steps

For schemas that predate tenant-scoped checkpoints, add `CheckpointScope` and `TenantId` to
`Subscriptions` and `ProjectionStatuses`. Backfill existing rows with `CheckpointScope.Global` and
`TenantId = Guid.Empty`. The keys include the name, scope and tenant. Version 1.0.1 already contains
these columns.

**SQL Server** requires an [application migration for checkpoint names](src/EventStoreCore.SqlServer/README.md#upgrading-checkpoint-names)
when upgrading from 1.0.1 or a beta. The nonclustered keys also include a computed `NameLength`.
This applies to `OutboxSubscriptions` when using the entity outbox. Check existing read models and
deliveries if names could have shared a checkpoint under the previous collation.

## Event type names

EventStore now persists a logical event type name in `DbEvent.TypeName`. By default, it uses snake_case based on the CLR type name (for example, `UserCreated` becomes `user_created`).

- Register custom names when needed: `builder.AddEvent<UserCreated>("user_created_v2")`.
- If you do not register an event, the default snake_case name is used automatically on write.
- Event materialization throws `EventMaterializationException` if the event type cannot be resolved.

### Migration steps

1. Add a `TypeName` column (NOT NULL, default empty string) to the `Events` table.
2. Populate `TypeName` for existing rows using your preferred backfill process.
3. Optionally tighten constraints (remove the default or enforce non-empty values) once values are populated.

## Global event-log reads

Use `IEventLogReader` to consume persisted events across every stream in
ascending global sequence order. `ExistingDbContext<TDbContext>()` registers a
scoped reader for dependency injection, and the same reader is available from
`dbContext.EventLog`.

```csharp
var options = new EventLogReadOptions
{
    AfterSequence = checkpoint,
    TenantId = tenantId,
    StreamTypes = ["orders"],
    EventTypes = ["order_created", "order_cancelled"],
    MaxCount = 500
};

await foreach (var @event in eventLogReader.ReadAsync(options, ct))
{
    await export.WriteAsync(@event, ct);
    checkpoint = @event.Sequence;
}
```

`AfterSequence` is exclusive. Each read captures the highest currently committed
unfiltered sequence, bounded by an explicit `ThroughSequence`. Explicit pages
return the effective bound as `HeadSequence`; pass the page's `NextSequence` as
the next `AfterSequence` and preserve `HeadSequence` as `ThroughSequence`.
Async enumeration performs that continuation automatically and excludes events
allocated a sequence above its initial bound.

The reader materializes aliases and schema upcasters exactly like stream reads.
It does not persist consumer checkpoints or make side effects atomic with
checkpoint storage; custom consumers should remain idempotent. PostgreSQL and
SQL Server writers registered through `ExistingDbContext<TDbContext>()` acquire
the provider's transaction-scoped sequence lock before allocation and retain it
through commit. `HeadSequence` is therefore a strict commit fence for those
writes: a later transaction cannot commit an event at or below the captured
head. Sequence gaps caused by rolled-back transactions remain valid.

### Checkpoint-ordering upgrade

The ordering fix has no schema migration. It does require every process that
writes `Events` or `OutboxMessages` in a database to use the updated runtime
registration before consumers rely on the commit fence. For a safe rollout,
quiesce writers, upgrade all writer instances, and then start subscriptions,
projection daemons, outbox dispatchers, and custom readers. A mixed deployment
with an older writer can still allocate without the transaction lock.

Existing checkpoints may already have skipped a late-committing row. The runtime
cannot infer that history; replay affected subscriptions from a known-safe
sequence and rebuild affected eventual projections after upgrading. Direct SQL
writers must acquire the same provider lock or be stopped. The lock serializes
sequence-allocating transactions until commit, so keep explicit transactions
that append events or outbox messages short.

Existing databases require an application-owned migration that makes
`Events.Sequence` the generated primary key and adds the unique
`(StreamId, StreamType, TenantId, Version)` index plus the `(TenantId, Sequence)`
and `(StreamType, Sequence)` read indexes. For event type filters,
[PostgreSQL](src/EventStoreCore.Postgres/README.md#upgrading-event-names) uses a
hash index on `TypeName`, SQLite indexes `(TypeName, Sequence)` and
[SQL Server](src/EventStoreCore.SqlServer/README.md#upgrading-event-names)
uses `(Sequence) INCLUDE (TypeName)`.

## Stream types

EventStore supports multiple streams with the same ID but different types, enabling scenarios like:
- Document upload/lifecycle stream and document analysis stream sharing the same document ID
- Order processing stream and order audit stream sharing the same order ID

Stream type is specified as the first parameter when calling `IEventStore` methods:

```csharp
// Create different stream types with the same ID
var docId = Guid.NewGuid();
eventStore.StartStream("document-lifecycle", docId, events: [new DocumentCreated()]);
eventStore.StartStream("document-analysis", docId, events: [new AnalysisStarted()]);

// Fetch specific stream types
var lifecycleStream = await eventStore.FetchForReadingAsync("document-lifecycle", docId);
var analysisStream = await eventStore.FetchForReadingAsync("document-analysis", docId);

// Default stream type (empty string)
eventStore.StartStream(docId, events: [new SomeEvent()]);
var stream = await eventStore.FetchForReadingAsync(docId);
```

**Default behavior**: Overloads without `streamType` default to an empty string `""`, maintaining backwards compatibility.

### Migration steps for existing databases

The complete persisted stream identity is `(Id, StreamType, TenantId)`. Do not
apply the stream-type migration using only the stream ID and type in a
multi-tenant store.

1. Add `StreamType` (NOT NULL, default empty string) and, if it is not already present, `TenantId` (NOT NULL, default `Guid.Empty`) to both the `Streams` and `Events` tables.
2. Backfill both columns before changing constraints.
3. Update the primary key on `Streams` to `(Id, StreamType, TenantId)`.
4. Make the generated `Events.Sequence` column the event-table primary key.
5. Add a unique index on `(StreamId, StreamType, TenantId, Version)`.
6. Update the foreign key relationship between `Events` and `Streams` to include both `StreamType` and `TenantId`.
7. Update lookup and ordering indexes to include the complete identity where appropriate.

**Note**: Changing primary keys in existing databases requires careful migration planning. Consider the impact on your application and data before applying these changes.

For a safe rollout, stop event-store writers, verify that `Sequence` values are
non-null and unique, apply the primary-key and unique-index migration, and only
then deploy binaries using this model. Keep the former composite columns and
their data intact. To roll back, stop writers again, restore the composite
`(StreamId, StreamType, TenantId, Version)` primary key before deploying the
previous binaries, and retain a unique `Sequence` index so global ordering and
deduplication remain protected during the transition.

## Provider setup and ownership

PostgreSQL, SQL Server, and SQLite applications own their `DbContext`, connection,
transactions, and EF Core migrations. Configure the model with the selected
provider package's `UseEventStore()` extension, then register the same context
with `ExistingDbContext<TDbContext>()`. The provider packages only configure the
EventStoreCore model; they do not create or migrate a separate database.

- PostgreSQL stores event and snapshot JSON in `jsonb`.
- SQL Server stores event and snapshot JSON in `nvarchar(max)`.
- SQLite stores serialized values in `TEXT`; in-memory databases require an
  open connection for their full lifetime.
- All three providers use `(Id, StreamType, TenantId)` as stream identity and enforce
  event versions within that identity.
- `EventId` values are generated or caller-supplied GUIDs with a uniqueness
  constraint. Treat them as stable deduplication keys, not chronological or
  sequential values.
- Global event-log reads use the generated `Events.Sequence` value as their
  stable, commit-ordered cross-stream cursor.
- Sequence-allocating event and entity-outbox transactions are serialized with
  a provider transaction lock; rollback can leave gaps but cannot expose a
  lower sequence after a higher committed checkpoint.
- Inline projections share the caller's EF Core transaction. Subscriptions and
  eventual projections are at-least-once.
- Daemon locks and provider-specific database migrations remain
  application-owned.

See the package READMEs for provider-specific setup and limitations.

## Optimistic concurrency

Use `AppendAsync` when callers need explicit expected-version semantics instead of fetch-and-append behavior.

```csharp
await eventStore.AppendAsync(
    streamId,
    ExpectedVersion.NoStream,
    [new AccountOpened()]);

await eventStore.AppendAsync(
    streamId,
    ExpectedVersion.Exact(3),
    [new FundsDeposited(100m)]);
```

Supported modes:

- `ExpectedVersion.Any`: append whether the stream exists or not.
- `ExpectedVersion.NoStream`: succeed only when the stream does not already exist.
- `ExpectedVersion.StreamExists`: succeed only when the stream already exists.
- `ExpectedVersion.Exact(version)`: succeed only when the stream exists at the supplied version.

When an expected-version check fails, or when two writers race and the database wins the tie-breaker, EventStore throws `EventStoreConcurrencyException`.

The final optimistic concurrency guard is enforced by the unique event-table
index over stream identity plus event version. This means concurrent writers to
the same stream cannot both commit the same next version.

## Runtime compatibility

The [1.0.1 upgrade notes](docs/PUBLIC_API.md#upgrading-from-101) cover existing
implementations, the admin SDK and CloudEvents. Keep the EventStoreCore packages
on the same version and review the EF migration before deploying.

All runtime and provider packages target `net10.0`. EventStoreCore uses EF Core
10, and the EF Core 10 relational and official provider packages ship only
`net10.0` assets. Earlier target frameworks therefore cannot be tested against
the dependency graph used by this release. The packages deliberately do not
declare cosmetic `net8.0` or `net9.0` targets.

## Idempotent appends

Use `AppendOperation` when a caller may retry after an ambiguous timeout or
connection failure. Assign every event a stable, globally unique ID before the
first attempt:

```csharp
var operation = new AppendOperation(
    streamId,
    ExpectedVersion.Exact(3),
    [
        new FundsDeposited(100m)
            .WithMetadata(metadata)
            .WithEventId(eventId)
    ])
{
    StreamType = "accounts",
    TenantId = tenantId
};

AppendResult result = await eventStore.AppendAsync(operation, ct);
```

`AppendResult` contains the previous and committed stream versions plus each
committed event ID, stream version, and global sequence. `WasAlreadyCommitted`
distinguishes a recovered retry result from the attempt that performed the write.

When a context is reused after another writer commits, fetch a new writable
stream before applying further changes. `FetchForWritingAsync` and `AppendAsync`
refresh an unchanged tracked stream's version from the database. Save or discard
pending changes to the same stream before calling `AppendAsync`.

For long streams, use `AppendAsync(AppendOperation)` when you only need the
commit result. EF Core reads the stream version and checks any supplied IDs
without loading the existing events. When a snapshot is due, the store reads
the events needed to update it. A first snapshot or a schema rebuild can
require the full history. Overloads returning `IReadOnlyStream` still load all
events after the write. See the [PostgreSQL append benchmark](benchmarks/EventStoreCore.AppendBenchmarks/README.md)
for a reproducible comparison.

Event IDs are global, not scoped by tenant or stream. Every event in a retryable
batch must have a caller-supplied ID. The IDs must resolve to the same
contiguous, ordered events with the same logical type, schema version,
serialized payload, and metadata.
Partial overlap, a changed order or payload, a different stream, or reuse of one
ID in a mixed identified/unidentified batch throws
`EventStoreIdempotencyConflictException`. An exact retry returns the original
result with `WasAlreadyCommitted = true`, even if the first writer commits
while the retry is reading the stream or later appends have advanced its version.

If serialization, snapshot creation or saving fails before commit, `AppendAsync`
discards the failed write and restores the caller's unrelated pending changes.
An exception from a post-save callback can occur after the append committed.
Use stable event IDs to check or retry an append when the outcome is uncertain.

The stream update, events, inline projections, and snapshots commit in the same
EF Core transaction. PostgreSQL, SQL Server, and SQLite use the existing unique
`Events.EventId` constraint, so this feature adds no table or migration.
Ordinary competing writes with different event IDs continue to use the existing
optimistic-concurrency rules.

## Project guidelines

- Keep public APIs small, composable, and backwards compatible.
- Document all `public` types and members with XML docs.
- Favor explicit configuration over magic defaults; surface options via builders.
- Keep EF Core provider logic isolated to provider-specific projects.
- Projections and subscriptions should be deterministic and idempotent.
- Add tests for new behaviors using `EventStoreCore.Testing` helpers.

## Testing



Install the test helpers:

```bash
dotnet add package EventStoreCore.Testing
```

Behavior-style tests call your stream extension methods directly. `Given` seeds history, `When` appends new events, and `Then` asserts only the new events in order.

```csharp
using EventStoreCore.Testing;

public sealed class ItemTypeTests : StreamBehaviorTest<ItemTypeState>
{
    [Fact]
    public void create_emits_created()
    {
        When(s => s.Create(itemTypeId, mspId, clientId, "Widget", "desc"));

        Then(new ItemTypeCreated(itemTypeId, mspId, clientId, "Widget", "desc"));
    }
}
```
