using System.Data.Common;
using EventStoreCore.Abstractions;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class EntityOutboxRetentionTests(PostgresFixture postgres, SqlServerFixture sqlServer)
    : IClassFixture<PostgresFixture>, IClassFixture<SqlServerFixture>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private const string Name = "orders";
    private const string Other = "audit";

    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    [InlineData("postgres", false)]
    [InlineData("postgres", true)]
    [InlineData("sqlserver", false)]
    [InlineData("sqlserver", true)]
    public async Task Cleanup_respects_replay_committed_just_before_delete(string provider, bool perTenant)
    {
        var beforeDelete = new BeforeDelete();
        await using var root = Build(provider, beforeDelete);
        await using var cleanup = root.CreateAsyncScope();
        var db = cleanup.ServiceProvider.GetRequiredService<Store>();
        var tenant = Guid.NewGuid();
        await SeedAsync(db, tenant, perTenant);
        var reader = cleanup.ServiceProvider.GetRequiredService<IOutboxReader>();

        await using var admin = root.CreateAsyncScope();
        var manager = admin.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();
        beforeDelete.Action = () => perTenant
            ? manager.ReplayAsync(Name, tenant, startSequence: 1, ct: _ct)
            : manager.ReplayAsync(Name, startSequence: 1, ct: _ct);

        Assert.Equal(0, await reader.CleanupAsync(2, _ct));
        Assert.Null(beforeDelete.Action);
        Assert.Equal(2, await db.Set<DbOutboxMessage>().CountAsync(_ct));

        // A replay of the second message still permits cleanup of the first.
        if (perTenant)
            await manager.ReplayAsync(Name, tenant, startSequence: 2, ct: _ct);
        else
            await manager.ReplayAsync(Name, startSequence: 2, ct: _ct);
        Assert.Equal(1, await reader.CleanupAsync(long.MaxValue, _ct));

        // Replaying after cleanup cannot restore the first message.
        if (perTenant)
            await manager.ReplayAsync(Name, tenant, startSequence: 1, ct: _ct);
        else
            await manager.ReplayAsync(Name, startSequence: 1, ct: _ct);
        Assert.Equal(2, await db.Set<DbOutboxMessage>().Select(m => m.Sequence).SingleAsync(_ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cleanup_rechecks_new_or_removed_checkpoints_before_delete(bool addTenant)
    {
        var beforeDelete = new BeforeDelete();
        await using var root = Build("sqlite", beforeDelete);
        await using var cleanup = root.CreateAsyncScope();
        var db = cleanup.ServiceProvider.GetRequiredService<Store>();
        var tenant = Guid.NewGuid();
        await SeedAsync(db, tenant, perTenant: false);
        var reader = cleanup.ServiceProvider.GetRequiredService<IOutboxReader>();
        await using var admin = root.CreateAsyncScope();
        beforeDelete.Action = async () =>
        {
            if (addTenant)
            {
                var manager = admin.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();
                await manager.ReplayAsync(Name, tenant, startSequence: 1, ct: _ct);
            }
            else
            {
                var other = admin.ServiceProvider.GetRequiredService<Store>();
                await other.Set<DbOutboxSubscription>().ExecuteDeleteAsync(_ct);
            }
        };

        Assert.Equal(0, await reader.CleanupAsync(2, _ct));
        Assert.Null(beforeDelete.Action);
        Assert.Equal(2, await db.Set<DbOutboxMessage>().CountAsync(_ct));
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll, false)]
    [InlineData(QueryTrackingBehavior.NoTracking, false)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution, true)]
    public async Task Reused_manager_reloads_the_checkpoint_and_leaves_other_work_pending(
        QueryTrackingBehavior tracking, bool perTenant)
    {
        await using var root = Build("sqlite", new BeforeDelete());
        await using var admin = root.CreateAsyncScope();
        var db = admin.ServiceProvider.GetRequiredService<Store>();
        var tenant = Guid.NewGuid();
        await SeedAsync(db, tenant, perTenant);
        db.ChangeTracker.QueryTrackingBehavior = tracking;
        var manager = admin.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();
        var pending = db.Add(new Item { Id = Guid.NewGuid() });
        var daemon = root.GetRequiredService<EntityOutboxDaemon<Store>>();
        var handler = new Handler();
        var key = perTenant ? CheckpointScopeKey.Tenant(tenant) : CheckpointScopeKey.Global;
        for (var pass = 0; pass < 2; pass++)
        {
            if (perTenant)
                await manager.ReplayAsync(Name, tenant, startSequence: 1, ct: _ct);
            else
                await manager.ReplayAsync(Name, startSequence: 1, ct: _ct);
            await using var batch = root.CreateAsyncScope();
            Assert.Equal(2, await daemon.ProcessNextBatchAsync(batch, handler, key, _ct));
        }

        Assert.Equal([1L, 2L, 1L, 2L], handler.Received);
        Assert.Equal(EntityState.Added, pending.State);
        Assert.Equal(EntityState.Added, db.Entry(pending.Entity).State);
        Assert.Empty(await db.Set<Item>().ToListAsync(_ct));
        Assert.Equal(tracking, db.ChangeTracker.QueryTrackingBehavior);
        Assert.Equal(1, await db.SaveChangesAsync(_ct));
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public async Task Manager_mutations_see_failures_saved_in_another_scope(QueryTrackingBehavior tracking)
    {
        await using var root = Build("sqlite", new BeforeDelete());
        await using var admin = root.CreateAsyncScope();
        var db = admin.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, Guid.Empty, perTenant: false);
        db.ChangeTracker.QueryTrackingBehavior = tracking;
        var manager = admin.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();
        await manager.PauseAsync(Name, _ct);
        Assert.Equal(SubscriptionState.Paused, (await manager.GetStatusAsync(Name, _ct))!.State);
        await manager.ResumeAsync(Name, _ct);

        await using var worker = root.CreateAsyncScope();
        var other = worker.ServiceProvider.GetRequiredService<Store>();
        await other.Set<DbOutboxSubscription>().Where(row => row.SubscriptionAssemblyQualifiedName == Name)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.State, SubscriptionState.DeadLettered)
                .SetProperty(row => row.FailedEventSequence, 3L), _ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.PauseAsync(Name, _ct));
        await manager.SkipFailedEventAsync(Name, _ct);
        Assert.Equal(3, (await manager.GetStatusAsync(Name, _ct))!.Position);
        Assert.Equal(2, (await manager.GetStatusAsync(Other, _ct))!.Position);
    }

    [Fact]
    public async Task Initial_replay_and_pause_keep_unrelated_edits_pending()
    {
        await using var root = Build("sqlite", new BeforeDelete());
        await using var admin = root.CreateAsyncScope();
        var db = admin.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, Guid.Empty, perTenant: false);
        var first = new Item { Id = Guid.NewGuid(), Label = "saved" };
        var second = new Item { Id = Guid.NewGuid() };
        db.AddRange(first, second);
        await db.SaveChangesAsync(_ct);
        first.Label = "dirty";
        db.Remove(second);

        var manager = admin.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();
        var tenant = Guid.NewGuid();
        await manager.ReplayAsync(Name, tenant, startSequence: 2, ct: _ct);
        await manager.PauseAsync(Name, tenant, _ct);
        Assert.Equal(SubscriptionState.Paused, (await manager.GetStatusAsync(Name, tenant, _ct))!.State);
        Assert.Equal(EntityState.Modified, db.Entry(first).State);
        Assert.Equal("dirty", first.Label);
        Assert.False(db.Entry(first).Property(item => item.Unchanged).IsModified);
        Assert.Equal(EntityState.Deleted, db.Entry(second).State);
        Assert.Equal(2, await db.Set<Item>().CountAsync(_ct));
        Assert.Equal("saved", await db.Set<Item>().Where(x => x.Id == first.Id).Select(x => x.Label).SingleAsync(_ct));
        Assert.Equal(2, await db.SaveChangesAsync(_ct));
    }

    [Fact]
    public async Task Manager_does_not_replace_unsaved_edits_to_the_target_checkpoint()
    {
        await using var root = Build("sqlite", new BeforeDelete());
        await using var admin = root.CreateAsyncScope();
        var db = admin.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, Guid.Empty, perTenant: false);
        var checkpoint = await db.Set<DbOutboxSubscription>()
            .SingleAsync(row => row.SubscriptionAssemblyQualifiedName == Name, _ct);
        checkpoint.Sequence = 42;
        var manager = admin.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ReplayAsync(Name, ct: _ct));
        Assert.Equal(42, checkpoint.Sequence);
        Assert.Equal(EntityState.Modified, db.Entry(checkpoint).State);
        Assert.Equal(2, (await manager.GetStatusAsync(Name, _ct))!.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_replay_does_not_leave_a_pending_reset_or_lose_application_changes(bool initialize)
    {
        await using var root = Build("sqlite", new BeforeDelete());
        await using var admin = root.CreateAsyncScope();
        var db = admin.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, Guid.Empty, perTenant: false);
        var pending = db.Add(new Item { Id = Guid.NewGuid() });
        var manager = admin.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();
        var tenant = Guid.NewGuid();
        Task ReplayAsync() => initialize
            ? manager.ReplayAsync(Name, tenant, startSequence: 1, ct: _ct)
            : manager.ReplayAsync(Name, startSequence: 1, ct: _ct);

        db.SavingChanges += Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(ReplayAsync);
        db.SavingChanges -= Cancel;
        Assert.Equal(EntityState.Added, pending.State);
        Assert.Equal(1, await db.SaveChangesAsync(_ct));
        Assert.Equal(2, (await manager.GetStatusAsync(Name, _ct))!.Position);
        Assert.False(await db.Set<DbOutboxSubscription>().AnyAsync(s => s.TenantId == tenant, _ct));
        await ReplayAsync();
        Assert.Equal(0, await db.Set<DbOutboxSubscription>()
            .Where(s => s.SubscriptionAssemblyQualifiedName == Name && s.TenantId == (initialize ? tenant : Guid.Empty))
            .Select(s => s.Sequence).SingleAsync(_ct));

        static void Cancel(object? sender, SavingChangesEventArgs args) => throw new OperationCanceledException();
    }

    private ServiceProvider Build(string provider, BeforeDelete hook)
    {
        var services = new ServiceCollection().AddLogging();
        var sqlite = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        services.AddDbContext<Store>(options =>
        {
            switch (provider)
            {
                case "postgres": options.UseNpgsql(postgres.ConnectionString); break;
                case "sqlserver": options.UseSqlServer(sqlServer.ConnectionString); break;
                default: options.UseSqlite(sqlite); break;
            }
            options.AddInterceptors(hook);
        });
        var gate = Substitute.For<IDistributedLock>();
        gate.AcquireAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(Substitute.For<IDistributedSynchronizationHandle>()));
        var locks = Substitute.For<IDistributedLockProvider>();
        locks.CreateLock(Arg.Any<string>()).Returns(gate);
        return services.AddSingleton(locks)
            .AddEntityOutbox<Store>(options => options.AddEvent<Created>("created"))
            .AddOutboxSubscription<Handler>(options => options.Name = Name)
            .AddOutboxSubscription<Audit>(options => options.Name = Other)
            .AddEntityOutboxDaemon<Store>()
            .BuildServiceProvider();
    }

    private async Task SeedAsync(Store db, Guid tenant, bool perTenant)
    {
        if (db.Database.IsSqlite()) await db.Database.OpenConnectionAsync(_ct);
        else await db.Database.EnsureDeletedAsync(_ct);
        await db.Database.EnsureCreatedAsync(_ct);
        foreach (var name in new[] { Name, Other })
        {
            db.Add(new DbOutboxSubscription
            {
                SubscriptionAssemblyQualifiedName = name,
                TenantId = perTenant ? tenant : Guid.Empty,
                CheckpointScope = perTenant ? CheckpointScope.Tenant : CheckpointScope.Global,
                Sequence = 2
            });
            db.Add(new DbOutboxMessage
            {
                EventId = Guid.NewGuid(), TenantId = tenant, Data = "{}",
                Type = typeof(Created).AssemblyQualifiedName!, TypeName = "created",
                Timestamp = DateTimeOffset.UtcNow, SourceEntityType = "item", ChangeKind = EntityChangeKind.Added
            });
        }
        await db.SaveChangesAsync(_ct);
        db.ChangeTracker.Clear();
    }

    private sealed class BeforeDelete : DbCommandInterceptor
    {
        public Func<Task>? Action { get; set; }
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Action is { } run && command.CommandText.StartsWith("DELETE", StringComparison.Ordinal))
            {
                Action = null;
                await run();
            }
            return result;
        }
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<Item>().HasKey(x => x.Id);
            if (Database.IsNpgsql()) Postgres.ModelBuilderExtensions.UseEntityOutbox(builder);
            else if (Database.IsSqlServer()) SqlServer.ModelBuilderExtensions.UseEntityOutbox(builder);
            else Sqlite.ModelBuilderExtensions.UseEntityOutbox(builder);
        }
    }

    private sealed record Created;
    private sealed class Item
    {
        public Guid Id { get; set; }
        public string? Label { get; set; }
        public int Unchanged { get; set; }
    }
    private sealed class Audit : IOutboxSubscription
    {
        public Task Handle(IOutboxEvent @event, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Handler : IOutboxSubscription
    {
        public List<long> Received { get; } = [];
        public Task Handle(IOutboxEvent @event, CancellationToken ct)
        {
            Received.Add(@event.Sequence);
            return Task.CompletedTask;
        }
    }
}
