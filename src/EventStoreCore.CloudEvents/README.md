# EventStoreCore.CloudEvents

Maps EventStoreCore subscription events to CloudEvents and delivers them through
an application-provided `ICloudEventSubscription`.

```csharp
services.AddEventStore(builder =>
{
    builder.AddCloudEventSubscription<MyCloudEventPublisher>(options =>
    {
        options.MapEvent<OrderCreated>(
            "com.example.order.created",
            "urn:example:orders",
            e => e.StreamId.ToString("D"));
    });
});
```

The integration uses the regular at-least-once subscription pipeline. Publisher
implementations must be idempotent. The mapping above uses the source EventStore
`EventId` as the delivery-deduplication key. The 1.0.1 custom overload
`MapEvent<TEvent>(transform)` preserves the ID returned by the transform. Supply
a stable ID there or call `MapEvent<TEvent>(transform, preserveCloudEventId: false)`
to select the EventStore ID. EventStoreCore owns checkpointing. The publisher
owns transport authentication, retries, and destination behavior.

## Entity outbox

Map ordinary EF entity-outbox events through the same publisher contract:

```csharp
services.AddCloudEventOutboxSubscription<MyCloudEventPublisher>(options =>
{
    options.MapEvent<OrderCreated>(
        "com.example.order.created",
        "urn:example:orders",
        e => e.SourceEntityKey);
});
```

Outbox mappings receive `IOutboxEvent<T>`. The adapter sets the CloudEvent ID
from the stable outbox event ID and adds `tenantid`, `outboxsequence`,
`sourceentitytype`, `sourceentitykey`, and `entitychangekind` extension
attributes. Set `preserveCloudEventId: true` on the custom mapping overload only
when the supplied ID is itself a stable deduplication key.
