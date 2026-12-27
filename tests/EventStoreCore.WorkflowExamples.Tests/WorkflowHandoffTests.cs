using DurableTask.Core.Exceptions;
using EventStoreCore.Abstractions;
using EventStoreCore.Testing;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;
using WorkflowExamples;
using Xunit;

namespace EventStoreCore.WorkflowExamples.Tests;

/// <summary>Exercises the documented subscriptions with SDK client doubles.</summary>
public sealed class WorkflowHandoffTests : StreamBehaviorTest<WorkflowHandoffTests.Order>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Keeps the most recent approval with its original event metadata.</summary>
    public sealed class Order : IState
    {
        /// <summary>The last approval applied to this order.</summary>
        public IEvent? Approval { get; private set; }

        /// <inheritdoc />
        public void Apply(IEvent @event) => Approval = @event;
    }

    private IEvent<OrderApproved> Approve(Guid? correlationId = null)
    {
        When(stream => stream.Append(new OrderApproved("Stockholm")
            .WithMetadata(new EventMetadata(correlationId))));
        IEvent? approval = null;
        ThenState(order => approval = order.Approval);
        return Assert.IsAssignableFrom<IEvent<OrderApproved>>(approval);
    }

    /// <summary>The daemon must wait for start acceptance before advancing its checkpoint.</summary>
    [Fact]
    public async Task Temporal_waits_for_the_start_response()
    {
        var client = Substitute.For<ITemporalClient>();
        var response = new TaskCompletionSource<WorkflowHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StartWorkflowAsync("FulfillOrder", Arg.Any<IReadOnlyCollection<object?>>(), Arg.Any<WorkflowOptions>())
            .Returns(response.Task);
        var approval = Approve();

        var handling = new TemporalFulfillment(client).Handle(approval, Token);
        Assert.False(handling.IsCompleted);
        response.SetResult(new WorkflowHandle(client, FulfillOrder.From(approval).InstanceId));
        await handling.WaitAsync(Token);
    }

    /// <summary>A lost start response must retry the same workflow and acknowledge a duplicate.</summary>
    [Fact]
    public async Task Temporal_retries_the_original_start_after_a_timeout()
    {
        var client = Substitute.For<ITemporalClient>();
        using var services = new ServiceCollection().AddSingleton(client)
            .AddEventStore(TemporalFulfillment.Register).BuildServiceProvider();
        var subscription = services.GetRequiredService<ISubscription>();
        var correlation = Guid.NewGuid();
        var approval = Approve(correlation);
        var id = $"fulfill-{approval.TenantId:N}-{approval.Id:N}";
        var expected = new FulfillOrder(approval.TenantId, approval.StreamId, approval.Id, correlation, "Stockholm");
        client.StartWorkflowAsync("FulfillOrder", Arg.Any<IReadOnlyCollection<object?>>(), Arg.Any<WorkflowOptions>())
            .Returns(Task.FromException<WorkflowHandle>(new TimeoutException()),
                Task.FromException<WorkflowHandle>(new WorkflowAlreadyStartedException("duplicate", id, "FulfillOrder", "run")));

        await Assert.ThrowsAsync<TimeoutException>(() => subscription.Handle(approval, Token));
        await subscription.Handle(approval, Token);

        await client.Received(2).StartWorkflowAsync("FulfillOrder",
            Arg.Is<IReadOnlyCollection<object?>>(args => args.Single()!.Equals(expected)),
            Arg.Is<WorkflowOptions>(o => o.Id == id && o.TaskQueue == "fulfillment"
                && o.IdConflictPolicy == WorkflowIdConflictPolicy.Fail
                && o.IdReusePolicy == WorkflowIdReusePolicy.RejectDuplicate
                && o.Rpc!.CancellationToken == Token));
    }

    /// <summary>A different workflow ID gives no evidence that the order was accepted.</summary>
    [Fact]
    public async Task Temporal_propagates_a_conflict_for_another_workflow()
    {
        var client = Substitute.For<ITemporalClient>();
        client.StartWorkflowAsync("FulfillOrder", Arg.Any<IReadOnlyCollection<object?>>(), Arg.Any<WorkflowOptions>())
            .Returns(Task.FromException<WorkflowHandle>(
                new WorkflowAlreadyStartedException("duplicate", "other", "FulfillOrder", "run")));
        var approval = Approve();

        await Assert.ThrowsAsync<WorkflowAlreadyStartedException>(
            () => new TemporalFulfillment(client).Handle(approval, Token));
    }

    /// <summary>Replay must protect active and completed instances even without a correlation ID.</summary>
    [Fact]
    public async Task Durable_replay_uses_the_same_instance_and_deduplicates_all_supported_statuses()
    {
        var client = Substitute.For<DurableTaskClient>("orders");
        await using var services = new ServiceCollection().AddSingleton(client)
            .AddEventStore(DurableFulfillment.Register).BuildServiceProvider();
        var subscription = services.GetRequiredService<ISubscription>();
        var approval = Approve();
        var id = $"fulfill-{approval.TenantId:N}-{approval.Id:N}";
        var expected = new FulfillOrder(approval.TenantId, approval.StreamId, approval.Id, approval.StreamId, "Stockholm");
        client.ScheduleNewOrchestrationInstanceAsync("FulfillOrder", expected, Arg.Any<StartOrchestrationOptions>(), Token)
            .Returns(Task.FromResult(id), Task.FromException<string>(new OrchestrationAlreadyExistsException("duplicate")));

        await subscription.Handle(approval, Token);
        await subscription.Handle(approval, Token);

        var statuses = StartOrchestrationOptionsExtensions.ValidDedupeStatuses.Select(s => s.ToString()).ToHashSet();
        await client.Received(2).ScheduleNewOrchestrationInstanceAsync("FulfillOrder", expected,
            Arg.Is<StartOrchestrationOptions>(o => o.InstanceId == id && statuses.SetEquals(o.DedupeStatuses!)), Token);
    }

    /// <summary>Do not acknowledge a canceled scheduling request.</summary>
    [Fact]
    public async Task Durable_propagates_cancellation()
    {
        var client = Substitute.For<DurableTaskClient>("orders");
        var canceled = new CancellationToken(canceled: true);
        client.ScheduleNewOrchestrationInstanceAsync("FulfillOrder", Arg.Any<object>(),
            Arg.Any<StartOrchestrationOptions>(), canceled).Returns(Task.FromCanceled<string>(canceled));
        var approval = Approve();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new DurableFulfillment(client).Handle(approval, canceled));
    }

    /// <summary>Two approvals of the same order can share a trace and still start distinct work.</summary>
    [Fact]
    public void Correlation_does_not_collapse_different_events()
    {
        var correlation = Guid.NewGuid();
        var first = FulfillOrder.From(Approve(correlation));
        var second = FulfillOrder.From(Approve(correlation));

        Assert.Equal(first.OrderId, second.OrderId);
        Assert.Equal(first.CorrelationId, second.CorrelationId);
        Assert.NotEqual(first.InstanceId, second.InstanceId);
    }
}
