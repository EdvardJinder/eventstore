using EventStoreCore.Abstractions;
using Medallion.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class ProjectionWorkerTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Only_the_projection_daemon_updates_the_view(bool daemonFirst, bool pause)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(_ct);
        var locks = Locks();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = locks.CreateLock("deliver");
        var polls = 0;
        // The second poll of the explicit subscription marks one full pass over all registrations.
        locks.CreateLock("deliver").Returns(_ =>
        {
            if (++polls == 2) completed.TrySetResult();
            return gate;
        });

        await using var services = BuildServices(o => o.UseSqlite(connection), locks, daemonFirst);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        db.Streams.StartStream(Guid.NewGuid(), events: [new Credit(5)]);
        await db.SaveChangesAsync(_ct);

        var projection = services.GetRequiredService<ProjectionDaemon<Store>>();
        var manager = scope.ServiceProvider.GetRequiredService<IProjectionManager>();
        Task Poll() => projection.ProcessProjectionAsync(Assert.Single(projection.Projections), _ct);
        await Poll();
        if (pause)
        {
            await manager.PauseAsync("balance", _ct);
            db.Streams.StartStream(Guid.NewGuid(), events: [new Credit(7)]);
            await db.SaveChangesAsync(_ct);
            await Poll();
        }

        var subscriptions = services.GetRequiredService<SubscriptionDaemon<Store>>();
        await subscriptions.StartAsync(_ct);
        try
        {
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        }
        finally
        {
            await subscriptions.StopAsync(_ct);
        }

        Assert.Equal(5, await db.Set<Balance>().SumAsync(x => x.Total, _ct));
        var status = await manager.GetStatusAsync("balance", _ct);
        Assert.Equal(pause ? ProjectionState.Paused : ProjectionState.Active, status!.State);
        Assert.Equal(1, status.Position);
        var ordinary = Assert.Single(await scope.ServiceProvider.GetRequiredService<ISubscriptionManager>()
            .GetAllStatusesAsync(_ct));
        Assert.Equal("deliver", ordinary.SubscriptionName);
        Assert.Equal(pause ? 2 : 1, ordinary.Position);

        if (pause)
        {
            await manager.ResumeAsync("balance", _ct);
            await Poll();
            Assert.Equal(12, await db.Set<Balance>().SumAsync(x => x.Total, _ct));
        }

        await manager.RebuildAsync("balance", _ct);
        await Poll();
        await Poll();
        Assert.Equal(pause ? 12 : 5, await db.Set<Balance>().SumAsync(x => x.Total, _ct));
    }

    [Fact]
    public async Task SqlServer_validates_only_the_explicit_names_even_with_long_projection_types()
    {
        var adapter = typeof(EventualProjectionSubscription<Store, BalanceProjection, Balance>);
        Assert.True(adapter.AssemblyQualifiedName!.Length > 500);
        var locks = Locks();
        // Name validation only needs the provider model. Keep the worker away from the database.
        locks.CreateLock("deliver").AcquireAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IDistributedSynchronizationHandle>(null!));
        await using var services = BuildServices(o => o.UseSqlServer("Server=unused"), locks, false);
        var subscriptions = services.GetRequiredService<SubscriptionDaemon<Store>>();
        await subscriptions.StartAsync(_ct);
        await subscriptions.StopAsync(_ct);
    }

    [Fact]
    public async Task Subscription_only_hosts_keep_the_existing_adapter_and_checkpoint()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(_ct);
        await using var services = BuildServices(o => o.UseSqlite(connection), Locks(), null);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        db.Streams.StartStream(Guid.NewGuid(), events: [new Credit(5)]);
        await db.SaveChangesAsync(_ct);
        var adapter = Assert.Single(services.GetServices<ISubscription>()
            .OfType<EventualProjectionSubscription<Store, BalanceProjection, Balance>>());
        var subscriptions = services.GetRequiredService<SubscriptionDaemon<Store>>();
        await using var batch = services.CreateAsyncScope();
        Assert.Equal(1, await subscriptions.ProcessNextBatchAsync(batch, adapter, _ct));
        Assert.Equal(5, await db.Set<Balance>().SumAsync(x => x.Total, _ct));
        Assert.Equal(adapter.GetType().AssemblyQualifiedName,
            (await db.Set<DbSubscription>().SingleAsync(_ct)).SubscriptionAssemblyQualifiedName);
    }

    private static ServiceProvider BuildServices(
        Action<DbContextOptionsBuilder> configure, IDistributedLockProvider locks, bool? daemonFirst) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton(locks)
            .AddDbContext<Store>(configure)
            .AddEventStore(b =>
            {
                b.ExistingDbContext<Store>();
                b.AddEvent<Credit>("credit");
                if (daemonFirst == true) b.AddProjectionDaemon<Store>();
                b.AddProjection<Store, BalanceProjection, Balance>(ProjectionMode.Eventual, o =>
                {
                    o.Name("balance");
                    o.Handles<Credit>();
                });
                b.AddSubscription<Delivery>(o => o.Name = "deliver");
                b.AddSubscriptionDaemon<Store>();
                if (daemonFirst == false) b.AddProjectionDaemon<Store>();
            })
            .BuildServiceProvider();

    private static IDistributedLockProvider Locks()
    {
        var locks = Substitute.For<IDistributedLockProvider>();
        var gate = Substitute.For<IDistributedLock>();
        var handle = Substitute.For<IDistributedSynchronizationHandle>();
        gate.TryAcquireAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IDistributedSynchronizationHandle?>(handle));
        gate.AcquireAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(handle));
        locks.CreateLock(Arg.Any<string>()).Returns(gate);
        return locks;
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            if (Database.IsSqlServer()) SqlServer.ModelBuilderExtensions.UseEventStore(b);
            else Sqlite.ModelBuilderExtensions.UseEventStore(b);
            b.Entity<Balance>();
        }
    }

    private sealed record Credit(int Amount);
    private sealed class Balance
    {
        public Guid Id { get; set; }
        public int Total { get; set; }
    }

    private sealed class Delivery : ISubscription
    {
        public Task Handle(IEvent @event, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class BalanceProjection : IProjection<Balance>
    {
        public static Task Evolve(Balance balance, IEvent @event, IProjectionContext context, CancellationToken ct)
        {
            balance.Id = @event.StreamId;
            balance.Total += ((Credit)@event.Data).Amount;
            return Task.CompletedTask;
        }

        public static Task ClearAsync(IProjectionContext context, CancellationToken ct) =>
            context.DbContext.Set<Balance>().ExecuteDeleteAsync(ct);
    }
}
