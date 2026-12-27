using DurableTask.Core.Exceptions;
using EventStoreCore;
using EventStoreCore.Abstractions;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;

namespace WorkflowExamples;

internal sealed class DurableFulfillment(DurableTaskClient client) : ISubscription<OrderApproved>
{
    public static void Register(IEventStoreBuilder builder) =>
        builder.AddSubscription<DurableFulfillment, OrderApproved>(options =>
        {
            options.Name = "durable-fulfillment";
            options.IncludeStreamType("orders");
        });

    public async Task Handle(IEvent<OrderApproved> approval, CancellationToken ct)
    {
        var input = FulfillOrder.From(approval);
        // Require a backend that honors deduplication for both active and terminal instances.
        var options = new StartOrchestrationOptions(input.InstanceId)
            .WithDedupeStatuses([.. StartOrchestrationOptionsExtensions.ValidDedupeStatuses]);

        try
        {
            await client.ScheduleNewOrchestrationInstanceAsync(nameof(FulfillOrder), input, options, ct);
        }
        catch (OrchestrationAlreadyExistsException)
        {
            // The hub already accepted this instance ID. Workflow recovery belongs to the worker.
        }
    }
}
