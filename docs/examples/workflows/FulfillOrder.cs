using EventStoreCore.Abstractions;

namespace WorkflowExamples;

internal sealed record OrderApproved(string Warehouse);

// The order stream ID identifies the order. Each approval requests one fulfillment.
internal sealed record FulfillOrder(
    Guid TenantId, Guid OrderId, Guid EventId, Guid CorrelationId, string Warehouse)
{
    internal string InstanceId => $"fulfill-{TenantId:N}-{EventId:N}";

    internal static FulfillOrder From(IEvent<OrderApproved> approval) =>
        new(approval.TenantId, approval.StreamId, approval.Id,
            approval.Metadata.CorrelationId ?? approval.StreamId, approval.Data.Warehouse);
}
