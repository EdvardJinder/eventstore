using EventStoreCore.Abstractions;
using EventStoreCore.SqlServer;
using Medallion.Threading.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EventStoreCore.Tests;

public sealed class SqlServerCheckpointNameTests(SqlServerFixture server) : IClassFixture<SqlServerFixture>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("case")]
    [InlineData("spaces")]
    [InlineData("length")]
    public async Task Subscription_dispatch_and_replay_target_the_exact_name(string scenario)
    {
        var (first, second) = Names(scenario);
        await using var services = Services().AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddSubscription<Consumer>(o => o.Name = first);
            b.AddSubscription<Consumer>(o => o.Name = second);
            b.AddSubscriptionDaemon<Store>();
        }).BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = await ResetDatabaseAsync(scope.ServiceProvider);
        db.Streams.StartStream(Guid.NewGuid(), events: [new Work()]);
        await db.SaveChangesAsync(_ct);

        var subscriptions = services.GetRequiredService<SubscriptionDaemon<Store>>();
        foreach (var registration in services.GetServices<SubscriptionRegistration>())
        {
            await using var batch = services.CreateAsyncScope();
            Assert.Equal(1, await subscriptions.ProcessNextBatchAsync(batch, registration, _ct, CheckpointScopeKey.Global));
        }
        var subscription = scope.ServiceProvider.GetRequiredService<ISubscriptionManager>();
        await subscription.ReplayAsync(second, ct: _ct);
        Assert.Equal(1, (await subscription.GetStatusAsync(first, _ct))!.Position);
        Assert.Equal(0, (await subscription.GetStatusAsync(second, _ct))!.Position);
        Assert.Null(await subscription.GetStatusAsync("pay  ", _ct));
    }

    [Theory]
    [InlineData("case")]
    [InlineData("spaces")]
    [InlineData("length")]
    public async Task Projection_dispatch_and_rebuild_target_the_exact_name(string scenario)
    {
        var (first, second) = Names(scenario);
        await using var services = Services().AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddProjection<Store, Consumer, View>(ProjectionMode.Eventual, o => o.Name(first));
            b.AddProjection<Store, Consumer, View>(ProjectionMode.Eventual, o => o.Name(second));
            b.AddProjectionDaemon<Store>();
        }).BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = await ResetDatabaseAsync(scope.ServiceProvider);
        db.Streams.StartStream(Guid.NewGuid(), events: [new Work()]);
        await db.SaveChangesAsync(_ct);

        var projections = services.GetRequiredService<ProjectionDaemon<Store>>();
        foreach (var registration in projections.Projections)
        {
            await projections.ProcessProjectionAsync(registration, _ct);
            await projections.ProcessProjectionAsync(registration, _ct);
        }
        Assert.Equal(2, await db.Set<View>().Select(v => v.Count).SingleAsync(_ct));

        var projection = scope.ServiceProvider.GetRequiredService<IProjectionManager>();
        await projection.RebuildAsync(second, _ct);
        Assert.Equal(1, (await projection.GetStatusAsync(first, _ct))!.Position);
        Assert.Equal(ProjectionState.Rebuilding, (await projection.GetStatusAsync(second, _ct))!.State);
        Assert.Null(await projection.GetStatusAsync("pay  ", _ct));
    }

    [Theory]
    [InlineData("case")]
    [InlineData("length")]
    public async Task Tenant_outbox_dispatch_and_replay_target_the_registered_name(string scenario)
    {
        var (first, second) = Names(scenario);
        var tenant = Guid.NewGuid();
        await using var services = Services()
            .AddEntityOutbox<Store>(o => o.AddEvent<Work>("work"))
            .AddOutboxSubscription<Consumer>(o => o.Name = first)
            .AddOutboxSubscription<OtherConsumer>(o => o.Name = second)
            .AddEntityOutboxDaemon<Store>(o => o.CheckpointScope = CheckpointScope.Tenant)
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = await ResetDatabaseAsync(scope.ServiceProvider);
        db.Add(new DbOutboxMessage
        {
            TenantId = tenant, EventId = Guid.NewGuid(), TypeName = "work",
            Type = typeof(Work).AssemblyQualifiedName!, Data = "{}", SourceEntityType = "item",
            ChangeKind = EntityChangeKind.Added, Timestamp = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(_ct);

        var daemon = services.GetRequiredService<EntityOutboxDaemon<Store>>();
        foreach (var registration in services.GetServices<OutboxSubscriptionRegistration>())
        {
            await using var batch = services.CreateAsyncScope();
            var handler = registration.Resolve(batch.ServiceProvider);
            Assert.Equal(1, await daemon.ProcessNextBatchAsync(
                batch, handler, registration, CheckpointScopeKey.Tenant(tenant), _ct));
        }
        var manager = scope.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();
        await manager.ReplayAsync(second, tenant, ct: _ct);
        Assert.Equal(1, (await manager.GetStatusAsync(first, tenant, _ct))!.Position);
        Assert.Equal(0, (await manager.GetStatusAsync(second, tenant, _ct))!.Position);
        Assert.Null(await manager.GetStatusAsync("pay ", tenant, _ct));
    }

    [Fact]
    public async Task Inline_registrations_of_the_same_type_keep_separate_checkpoints()
    {
        string[] names = ["pay", "PAY", "pay "];
        await using var services = Services().AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            foreach (var name in names)
                b.AddProjection<Store, Consumer, View>(ProjectionMode.Inline, o => o.Name(name));
        }).BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = await ResetDatabaseAsync(scope.ServiceProvider);
        db.Streams.StartStream(Guid.NewGuid(), events: [new Work()]);
        await db.SaveChangesAsync(_ct);

        var rows = await db.Set<DbProjectionStatus>().AsNoTracking().ToListAsync(_ct);
        Assert.Equal(names.Order(StringComparer.Ordinal), rows.Select(x => x.ProjectionName).Order(StringComparer.Ordinal));
        Assert.All(rows, x => Assert.Equal(1, x.Position));
        var rebuilding = Assert.Single(await db.Set<DbProjectionStatus>().ToListAsync(_ct), x => x.ProjectionName == "pay ");
        rebuilding.State = ProjectionState.Rebuilding;
        await db.SaveChangesAsync(_ct);
        db.Streams.StartStream(Guid.NewGuid(), events: [new Work()]);
        await db.SaveChangesAsync(_ct);
        rows = await db.Set<DbProjectionStatus>().AsNoTracking().ToListAsync(_ct);
        Assert.All(rows, x => Assert.Equal(x.ProjectionName == "pay " ? 1 : 2, x.Position));
    }

    [Fact]
    public async Task Faults_do_not_overwrite_a_neighbouring_checkpoint()
    {
        await using var services = Services().AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddSubscription<Consumer>(o => o.Name = "pay ");
            b.AddProjection<Store, Consumer, View>(ProjectionMode.Eventual, o => o.Name("pay "));
            b.AddSubscriptionDaemon<Store>();
            b.AddProjectionDaemon<Store>();
        }).BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = await ResetDatabaseAsync(scope.ServiceProvider);
        db.Streams.StartStream(Guid.NewGuid(), events: [new Work()]);
        db.ChangeTracker.Entries<DbEvent>().Single().Entity.Data = "{";
        db.Add(new DbSubscription { SubscriptionAssemblyQualifiedName = "pay", State = SubscriptionState.Paused });
        db.Add(new DbProjectionStatus { ProjectionName = "pay", State = ProjectionState.Paused });
        await db.SaveChangesAsync(_ct);

        await using var batch = services.CreateAsyncScope();
        var subscriptions = services.GetRequiredService<SubscriptionDaemon<Store>>();
        await subscriptions.ProcessNextBatchAsync(
            batch, services.GetRequiredService<SubscriptionRegistration>(), _ct, CheckpointScopeKey.Global);
        var projections = services.GetRequiredService<ProjectionDaemon<Store>>();
        await Assert.ThrowsAsync<EventMaterializationException>(
            () => projections.ProcessProjectionAsync(projections.Projections.Single(), _ct));

        var subscription = scope.ServiceProvider.GetRequiredService<ISubscriptionManager>();
        var projection = scope.ServiceProvider.GetRequiredService<IProjectionManager>();
        Assert.Equal(SubscriptionState.Paused, (await subscription.GetStatusAsync("pay", _ct))!.State);
        Assert.Equal(ProjectionState.Paused, (await projection.GetStatusAsync("pay", _ct))!.State);
        Assert.Equal(1, (await subscription.GetStatusAsync("pay ", _ct))!.FailedEventSequence);
        Assert.Equal(1, (await projection.GetStatusAsync("pay ", _ct))!.FailedEventSequence);
    }

    [Fact]
    public async Task Oversized_inline_name_aborts_before_evolving_or_persisting()
    {
        var name = new string('x', 500) + " ";
        await using var services = Services().AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddProjection<Store, Consumer, View>(ProjectionMode.Inline, o => o.Name(name));
        }).BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = await ResetDatabaseAsync(scope.ServiceProvider);
        db.Streams.StartStream(Guid.NewGuid(), events: [new Work()]);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => db.SaveChangesAsync(_ct));
        Assert.Empty(db.ChangeTracker.Entries<View>());
        Assert.False(await db.Events.AnyAsync(_ct));
        Assert.False(await db.Set<DbProjectionStatus>().AnyAsync(_ct));
    }

    [Theory]
    [InlineData("subscription")]
    [InlineData("projection")]
    [InlineData("outbox")]
    public async Task Daemon_rejects_oversized_names_at_startup(string kind)
    {
        var name = new string('x', 500) + (kind == "outbox" ? "x" : " ");
        var collection = Services();
        if (kind == "outbox")
        {
            collection.AddEntityOutbox<Store>(_ => { })
                .AddOutboxSubscription<Consumer>(o => o.Name = name)
                .AddEntityOutboxDaemon<Store>();
        }
        else
        {
            collection.AddEventStore(b =>
            {
                b.ExistingDbContext<Store>();
                if (kind == "subscription")
                {
                    b.AddSubscription<Consumer>(o => o.Name = name);
                    b.AddSubscriptionDaemon<Store>();
                }
                else
                {
                    b.AddProjection<Store, Consumer, View>(ProjectionMode.Eventual, o => o.Name(name));
                    b.AddProjectionDaemon<Store>();
                }
            });
        }
        await using var services = collection.BuildServiceProvider();
        var daemon = services.GetRequiredService<IHostedService>();
        try
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => daemon.StartAsync(_ct));
        }
        finally
        {
            await daemon.StopAsync(_ct);
        }
    }

    private IServiceCollection Services() => new ServiceCollection()
        .AddLogging()
        .AddSingleton<Medallion.Threading.IDistributedLockProvider>(
            new SqlDistributedSynchronizationProvider(server.ConnectionString))
        .AddDbContext<Store>(o => o.UseSqlServer(server.ConnectionString));

    private async Task<Store> ResetDatabaseAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<Store>();
        await db.Database.EnsureDeletedAsync(_ct);
        await db.Database.EnsureCreatedAsync(_ct);
        return db;
    }

    private static (string First, string Second) Names(string scenario)
    {
        var prefix = new string('界', 499);
        return scenario switch
        {
            "case" => ("pay", "PAY"),
            "spaces" => ("pay", "pay "),
            "length" => (prefix + "x", prefix + "y"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.UseEventStore();
            builder.UseEntityOutbox();
            builder.Entity<View>().HasKey(x => x.Id);
        }
    }

    private sealed record Work;
    private sealed class View
    {
        public Guid Id { get; set; }
        public int Count { get; set; }
    }

    private sealed class OtherConsumer : Consumer;
    private class Consumer : ISubscription, IOutboxSubscription, IProjection<View>
    {
        public Task Handle(IEvent @event, CancellationToken ct) => Task.CompletedTask;
        public Task Handle(IOutboxEvent @event, CancellationToken ct) => Task.CompletedTask;
        public static Task Evolve(View view, IEvent @event, IProjectionContext context, CancellationToken ct)
        {
            view.Id = @event.StreamId;
            view.Count++;
            return Task.CompletedTask;
        }

        public static Task ClearAsync(IProjectionContext context, CancellationToken ct) => Task.CompletedTask;
    }
}
