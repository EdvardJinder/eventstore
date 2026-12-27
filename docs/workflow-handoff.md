# Starting workflows from subscriptions

An `OrderApproved` event has committed. Should the application send one
notification, publish a message, or manage a reservation that might expire?

| What the application needs | Where the work belongs |
| --- | --- |
| Send one receipt or update a search index | A plain `ISubscription<OrderApproved>` with an idempotent destination |
| Run one reminder tomorrow | A [scheduler-backed subscription](../README.md#durable-scheduled-work) |
| Notify several independent services | The [MassTransit subscription](../src/EventStoreCore.MassTransit/README.md) and its consumers |
| Reserve stock, wait for payment, then ship or release the reservation on timeout | A Temporal workflow or Durable Task orchestration started by a subscription |

EventStoreCore stores the event and delivers it at least once. Its daemon owns
the subscription checkpoint, retries of the handoff and administrative replay.
The workflow engine persists progress across waits and worker restarts. The
application defines activities, retry policies, timers and compensation there.
Keep remote calls out of inline handlers and projections, where the original
database transaction can still roll back.

## Choose the identity before starting work

The [sample contract](examples/workflows/FulfillOrder.cs) models one fulfillment
per approval on an `orders` stream. The order ID is the stream ID. Copy the
contract and **one** of the two subscriptions below into the application.
On the worker, register the workflow or orchestrator under the name
`FulfillOrder` and accept the corresponding input record.

| Field | Choice in these examples |
| --- | --- |
| `EventId` | `approval.Id`, the persistent ID of this approval. Reuse it on every attempt. |
| Workflow or instance ID | `fulfill-{TenantId:N}-{EventId:N}`. Reserve this prefix for this operation in the target namespace or task hub. |
| `CorrelationId` | `approval.Metadata.CorrelationId ?? approval.StreamId`. Use it for tracing related work. Two approvals can share this value. |
| Order ID | `approval.StreamId`. Pass it and the tenant ID to activities that access order data. |

If the business rule is one ongoing workflow *per order*, key that workflow by
tenant and order instead. Deliver later approvals as signals or external events
and persist the processed event IDs in the receiver. A shared workflow ID alone
cannot tell a new signal from a redelivery.

## Register the subscription

The host supplies the existing EF Core context, an `IDistributedLockProvider`
and a long-lived SDK client. Add the chosen registration to the application's
existing `AddEventStore` configuration. The subscription daemon resolves
singleton subscriptions. Keep per-delivery data local to `Handle`.

### Temporal

Use [TemporalFulfillment.cs](examples/workflows/TemporalFulfillment.cs) with
`Temporalio` 1.23.0. Connect the client and the worker to the same namespace
and have the worker poll the `fulfillment` task queue.

```csharp
services.AddSingleton<ITemporalClient>(temporalClient);
services.AddEventStore(builder =>
{
    builder.ExistingDbContext<OrdersDbContext>();
    TemporalFulfillment.Register(builder);
    builder.AddSubscriptionDaemon<OrdersDbContext>();
});
```

The subscription awaits `StartWorkflowAsync`. Its [start options](https://dotnet.temporal.io/api/Temporalio.Client.WorkflowOptions.html)
reject a conflicting running ID and reuse of a retained closed ID.
It accepts `WorkflowAlreadyStartedException` only for the requested ID.
Temporal can check a closed ID only while the execution is
[retained in the namespace](https://docs.temporal.io/workflow-execution/workflowid-runid).

### Durable Task

Use [DurableFulfillment.cs](examples/workflows/DurableFulfillment.cs) with
`Microsoft.DurableTask.Client` 1.28.0 and a client implementation connected
to the worker's task hub.

```csharp
services.AddSingleton<DurableTaskClient>(durableClient);
services.AddEventStore(builder =>
{
    builder.ExistingDbContext<OrdersDbContext>();
    DurableFulfillment.Register(builder);
    builder.AddSubscriptionDaemon<OrdersDbContext>();
});
```

The subscription awaits `ScheduleNewOrchestrationInstanceAsync` with the same
instance ID on every attempt. It requests [all supported deduplication statuses](https://github.com/microsoft/durabletask-dotnet/blob/main/src/Client/Core/StartOrchestrationOptionsExtensions.cs),
including completed and failed instances, and acknowledges
`OrchestrationAlreadyExistsException`. Verify that the selected backend honors
these settings. [Backend defaults can allow a completed instance to start again](https://learn.microsoft.com/dotnet/api/microsoft.durabletask.client.durabletaskclient.scheduleneworchestrationinstanceasync).
Do not rely on a separate status lookup followed by a start. Two callers can
both observe a missing instance.

### How MassTransit compares

The existing [MassTransit adapter](../src/EventStoreCore.MassTransit/MassTransitSubscription.cs)
awaits publication, sets `MessageId` to the source event ID and adds stream ID,
tenant ID and stream version headers. Its consumer can start a workflow using
the same identity rules. Include the event ID and correlation ID in the
transformed message if they must travel beyond the broker. Choose a single
route to fulfillment so a direct subscription and a consumer do not both
dispatch the same work.

## A lost response and a replay

1. The daemon delivers approval A. The engine accepts the start. The response
   times out or the process stops before its checkpoint commits.
2. The daemon delivers A again. Reuse the same input and instance ID. Return
   after the engine accepts the start or confirms a duplicate. Let timeouts,
   cancellation and unexpected errors propagate. Waiting for the whole order
   to ship would hold up the subscription.
3. If the workflow later fails, recover it in the workflow engine. A duplicate
   start confirms a previous handoff. Check the workflow's result to determine
   whether the order actually shipped.

An operator replay through `ISubscriptionManager.ReplayAsync` redelivers matching
events with their original IDs. A workflow engine can also replay its own history
to reconstruct state. Only the former calls the EventStoreCore subscription again.
Keep [subscription names and filters](daemon-identities-and-filtering.md) stable.

Before replaying older events, compare the replay range with namespace retention
and hub purges. If the engine has forgotten an ID, a replay can start work again.
For longer replay windows, retain a durable receipt per operation, tenant and
event ID at the destination. Record the receipt atomically with the business
effect or pass an idempotency key to the external service. For example, key
the shipment by tenant, approval ID and the ship action. A crash between an
independent receipt write and a call to a carrier can otherwise lose or repeat
that call. Use an isolated destination for historical dry runs.

## Run the examples' tests

```sh
dotnet test tests/EventStoreCore.WorkflowExamples.Tests -c Release -p:GeneratePackageOnBuild=false
```

The [tests](../tests/EventStoreCore.WorkflowExamples.Tests/WorkflowHandoffTests.cs)
compile these files against both SDKs and use EventStoreCore.Testing events
and client doubles. No workflow server is needed. Before deployment, submit
the same approval twice to a test namespace or hub, then repeat after completion.
Verify that only one fulfillment starts and check the backend's purge policy.
