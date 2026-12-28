using EventStoreCore.Abstractions;
using EventStoreCore.Hangfire;
using EventStoreCore.Quartz;
using EventStoreCore.Scheduling;
using EventStoreCore.TickerQ;
using Hangfire;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Quartz;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Interfaces.Managers;

namespace EventStoreCore.Tests;

[Collection(SchedulerTestCollection.Name)]
[Trait("Category", "Containers")]
public sealed class SchedulerRestartTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Theory]
    [InlineData("Hangfire", false)]
    [InlineData("Quartz", false)]
    [InlineData("TickerQ", false)]
    [InlineData("Hangfire", true)]
    public async Task Restart_stops_at_unfinished_claim_until_expiry_or_completion(
        string provider, bool completedByOwner)
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = new List<Guid>();
        var reminders = new List<Guid>();
        await using var root = BuildProvider(s =>
        {
            ValueTask Record(Guid id)
            {
                calls.Add(id);
                return ValueTask.CompletedTask;
            }

            switch (provider)
            {
                case "Hangfire":
                    s.UsingHangfire();
                    s.On<OrderPlaced>().Hangfire("reminder", (e, _, _, _) =>
                    {
                        reminders.Add(e.Id);
                        return ValueTask.CompletedTask;
                    });
                    s.On<OrderPlaced>().Hangfire("timeout", (e, _, _, _) => Record(e.Id));
                    break;
                case "Quartz":
                    s.UsingQuartz();
                    s.On<OrderPlaced>().Quartz("timeout", (e, _, _, _) => Record(e.Id));
                    break;
                case "TickerQ":
                    s.UsingTickerQ();
                    s.On<OrderPlaced>().TickerQ("timeout", (e, _, _, _) => Record(e.Id));
                    break;
            }
        });
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureDeletedAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
        var tenant = Guid.NewGuid();
        var first = Guid.NewGuid();
        var interrupted = Guid.NewGuid();
        var last = Guid.NewGuid();
        var result = await db.Streams.AppendAsync(new AppendOperation(Guid.NewGuid(), ExpectedVersion.NoStream,
        [
            new OrderPlaced().WithEventId(first),
            new OrderPlaced().WithEventId(interrupted),
            new OrderPlaced().WithEventId(last)
        ]) { TenantId = tenant }, ct);

        // A previous worker committed its claim, then stopped before scheduling or checkpointing.
        var claim = new DbSchedulerEventApplication
        {
            ProviderName = provider,
            RegistrationName = "timeout",
            TenantId = tenant,
            EventId = interrupted,
            ClaimId = Guid.NewGuid(),
            CreatedAtUtc = DateTime.UtcNow
        };
        db.Add(claim);
        await db.SaveChangesAsync(ct);

        Assert.Equal(1, await PollAsync(root));
        Assert.Equal(0, await PollAsync(root));
        Assert.Equal(0, await PollAsync(root));
        var checkpoints = db.Set<DbSubscription>().AsNoTracking();
        var checkpoint = await checkpoints.SingleAsync(ct);
        Assert.Equal(result.Events[0].GlobalSequence, checkpoint.Sequence);
        Assert.Equal(SubscriptionState.Active, checkpoint.State);
        Assert.Equal(0, checkpoint.AttemptCount);
        Assert.Null(checkpoint.FailedEventSequence);
        Assert.Null(checkpoint.LastError);
        Assert.Equal([first], calls);

        if (completedByOwner)
            claim.CompletedAtUtc = DateTime.UtcNow;
        else
            claim.CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10);
        await db.SaveChangesAsync(ct);

        Assert.Equal(2, await PollAsync(root));
        Assert.Equal(0, await PollAsync(root));
        Assert.Equal(result.Events[2].GlobalSequence, (await checkpoints.SingleAsync(ct)).Sequence);
        Guid[] expected = completedByOwner ? [first, last] : [first, interrupted, last];
        Assert.Equal(expected, calls);
        if (provider == "Hangfire")
            Assert.Equal([first, interrupted, last], reminders);
        Assert.False(await db.Set<DbSchedulerEventApplication>().AnyAsync(x => x.CompletedAtUtc == null, ct));
    }

    [Fact]
    public async Task Losing_ownership_does_not_checkpoint_the_event_or_block_another_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var successor = Guid.NewGuid();
        var calls = new List<Guid>();
        await using var root = BuildProvider(s =>
        {
            s.UsingHangfire();
            s.On<OrderPlaced>().Hangfire("timeout", async (e, _, sp, token) =>
            {
                calls.Add(e.TenantId);
                if (e.TenantId == tenant)
                {
                    // Simulate takeover while the original worker is still running.
                    await sp.GetRequiredService<Store>().Set<DbSchedulerEventApplication>()
                        .Where(x => x.EventId == e.Id)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ClaimId, successor), token);
                }
            });
        });
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureDeletedAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
        foreach (var id in new[] { tenant, other })
        {
            await db.Streams.AppendAsync(new AppendOperation(Guid.NewGuid(), ExpectedVersion.NoStream,
                [new OrderPlaced()]) { TenantId = id }, ct);
        }

        Assert.Equal(0, await PollAsync(root, tenant));
        Assert.Equal(0, await PollAsync(root, tenant));
        Assert.Equal(1, await PollAsync(root, other));
        var checkpoint = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(x => x.TenantId == tenant, ct);
        Assert.Equal(0, checkpoint.Sequence);
        Assert.Null(checkpoint.LastAttemptAt);
        Assert.Equal(SubscriptionState.Active, checkpoint.State);
        var claim = await db.Set<DbSchedulerEventApplication>().SingleAsync(x => x.TenantId == tenant, ct);
        Assert.Equal(successor, claim.ClaimId);
        Assert.Null(claim.CompletedAtUtc);

        claim.CompletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        Assert.Equal(1, await PollAsync(root, tenant));
        Assert.Equal([tenant, other], calls);
    }

    private ServiceProvider BuildProvider(Action<ISchedulerBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<Store>(o => o.UseNpgsql(fixture.ConnectionString));
        services.AddSingleton(Substitute.For<IBackgroundJobClient>());
        services.AddSingleton(Substitute.For<ITimeTickerManager<TimeTickerEntity>>());
        var factory = Substitute.For<ISchedulerFactory>();
        factory.GetScheduler(Arg.Any<CancellationToken>()).Returns(Substitute.For<IScheduler>());
        services.AddSingleton(factory);
        services.AddEventStore(builder =>
        {
            builder.ExistingDbContext<Store>();
            builder.AddEvent<OrderPlaced>("order_placed");
            builder.AddScheduler(configure);
            builder.AddSubscriptionDaemon<Store>(_ => Substitute.For<IDistributedLockProvider>(), options =>
            {
                options.CheckpointFrequency = 10;
                options.MaxRetryAttempts = 1;
            });
        });

        return services.BuildServiceProvider();
    }

    private static async Task<int> PollAsync(ServiceProvider root, Guid? tenantId = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var daemon = root.GetRequiredService<SubscriptionDaemon<Store>>();
        var subscription = root.GetRequiredService<ISubscription>();
        await using var batch = root.CreateAsyncScope();
        return tenantId.HasValue
            ? await daemon.ProcessNextBatchAsync(batch, subscription, ct, tenantId.Value)
            : await daemon.ProcessNextBatchAsync(batch, subscription, ct);
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder) =>
            EventStoreCore.Postgres.ModelBuilderExtensions.UseEventStore(builder);
    }
}
