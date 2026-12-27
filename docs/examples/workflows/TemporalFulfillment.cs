using EventStoreCore;
using EventStoreCore.Abstractions;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace WorkflowExamples;

internal sealed class TemporalFulfillment(ITemporalClient client) : ISubscription<OrderApproved>
{
    public static void Register(IEventStoreBuilder builder) =>
        builder.AddSubscription<TemporalFulfillment, OrderApproved>(options =>
        {
            options.Name = "temporal-fulfillment";
            options.IncludeStreamType("orders");
        });

    public async Task Handle(IEvent<OrderApproved> approval, CancellationToken ct)
    {
        var input = FulfillOrder.From(approval);
        var options = new WorkflowOptions(input.InstanceId, "fulfillment")
        {
            IdConflictPolicy = WorkflowIdConflictPolicy.Fail,
            IdReusePolicy = WorkflowIdReusePolicy.RejectDuplicate,
            Rpc = new() { CancellationToken = ct }
        };

        try
        {
            await client.StartWorkflowAsync(nameof(FulfillOrder), [input], options);
        }
        catch (WorkflowAlreadyStartedException ex) when (ex.WorkflowId == input.InstanceId)
        {
            // A retry or replay found the start already accepted for this approval.
        }
    }
}
