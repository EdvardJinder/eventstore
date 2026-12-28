using EventStoreCore.Abstractions;
using Medallion.Threading;
using Medallion.Threading.Postgres;
using Medallion.Threading.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class ProjectionRecoveryTests(PostgresFixture postgres, SqlServerFixture sqlServer)
    : IClassFixture<PostgresFixture>, IClassFixture<SqlServerFixture>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly Failures _failures = new();
    private readonly string _database = $"recovery{Guid.NewGuid():N}";
    private const string Name = "work-view";

    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("postgres", false)]
    [InlineData("sqlserver", false)]
    [InlineData("sqlite", true)]
    public async Task Skip_replays_only_uncommitted_matching_events_before_the_failure(
        string provider, bool perTenant)
    {
        await using var services = BuildServices(provider, perTenant);
        await using var scope = services.CreateAsyncScope();
        var db = await InitializeStoreAsync(scope.ServiceProvider);
        var tenant = Guid.NewGuid();
        db.Streams.StartStream("work", Guid.NewGuid(), tenant, events: [new Work(1)]);
        await db.SaveChangesAsync(_ct);
        await PollAsync(services);

        // Gaps in the matching sequence include both persisted and CLR filters.
        db.Streams.StartStream("other", Guid.NewGuid(), tenant, events: [new Work(10)]);
        await db.SaveChangesAsync(_ct);
        if (perTenant)
        {
            db.Streams.StartStream("work", Guid.NewGuid(), Guid.NewGuid(), events: [new Work(20)]);
            await db.SaveChangesAsync(_ct);
        }
        db.Streams.StartStream("work", Guid.NewGuid(), tenant,
            events: [new Other(), new Work(2), new Work(3), new Work(4)]);
        await db.SaveChangesAsync(_ct);
        _failures.Event = 3;
        if (perTenant)
        {
            // Tenant faults are isolated by the daemon.
            await PollAsync(services);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => PollAsync(services));
        }

        var manager = scope.ServiceProvider.GetRequiredService<IProjectionManager>();
        Task SkipAsync() => perTenant
            ? manager.SkipFailedEventAsync(Name, tenant, _ct)
            : manager.SkipFailedEventAsync(Name, _ct);
        Task<DbProjectionStatus> StatusAsync() => db.Set<DbProjectionStatus>().AsNoTracking()
            .SingleAsync(s => s.TenantId == (perTenant ? tenant : Guid.Empty), _ct);
        var faulted = await StatusAsync();
        Assert.Equal(ProjectionState.Faulted, faulted.State);
        Assert.Equal(1, faulted.Position);
        Assert.Equal(perTenant ? 6 : 5, faulted.FailedEventSequence);

        await SkipAsync();
        var skipped = await StatusAsync();
        Assert.Equal(faulted.FailedEventSequence, skipped.Position);
        Assert.Equal(ProjectionState.Active, skipped.State);
        Assert.Null(skipped.FailedEventSequence);
        Assert.Null(skipped.LastError);
        await PollAsync(services);
        await PollAsync(services);

        var totals = await db.Set<View>().OrderBy(v => v.Total).Select(v => v.Total).ToArrayAsync(_ct);
        int[] expected = perTenant ? [1, 6, 20] : [1, 6];
        Assert.Equal(expected, totals);
        Assert.Equal(faulted.FailedEventSequence + 1, (await StatusAsync()).Position);
    }

    [Fact]
    public async Task Failed_replay_keeps_original_fault_and_does_not_leak_changes_into_the_caller()
    {
        await using var services = BuildServices("sqlite");
        await using var scope = services.CreateAsyncScope();
        var db = await InitializeStoreAsync(scope.ServiceProvider);
        db.Streams.StartStream("work", Guid.NewGuid(), events: [new Work(1), new Work(2), new Work(3)]);
        await db.SaveChangesAsync(_ct);
        _failures.Event = 3;
        await Assert.ThrowsAsync<InvalidOperationException>(() => PollAsync(services));
        var manager = scope.ServiceProvider.GetRequiredService<IProjectionManager>();

        _failures.Event = 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SkipFailedEventAsync(Name, _ct));
        await db.SaveChangesAsync(_ct);
        Assert.Empty(await db.Set<View>().ToArrayAsync(_ct));
        var faulted = await manager.GetStatusAsync(Name, _ct);
        Assert.Equal(ProjectionState.Faulted, faulted!.State);
        Assert.Equal(0, faulted.Position);
        Assert.Equal(3, faulted.FailedEventSequence);
        Assert.Contains("Failed 3", faulted.LastError);

        _failures.Event = 3;
        await manager.SkipFailedEventAsync(Name, _ct);
        Assert.Equal(3, await db.Set<View>().Select(v => v.Total).SingleAsync(_ct));
    }

    [Theory]
    [InlineData("sqlite", false, false)]
    [InlineData("postgres", false, false)]
    [InlineData("sqlserver", false, false)]
    [InlineData("sqlite", true, false)]
    [InlineData("postgres", true, false)]
    [InlineData("sqlserver", true, false)]
    [InlineData("sqlite", false, true)]
    [InlineData("sqlite", true, true)]
    public async Task Failed_clear_rolls_back_deletions_and_checkpoint_until_retry(
        string provider, bool automatic, bool cancel)
    {
        await using var services = BuildServices(provider);
        await using var scope = services.CreateAsyncScope();
        var db = await InitializeStoreAsync(scope.ServiceProvider);
        db.Streams.StartStream("work", Guid.NewGuid(), events: [new Work(1)]);
        await db.SaveChangesAsync(_ct);
        await PollAsync(services);
        db.Add(new View { Id = Guid.NewGuid(), Total = 99 });
        await db.SaveChangesAsync(_ct);
        if (automatic)
        {
            await db.Set<DbProjectionStatus>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, 1), _ct);
        }

        var manager = scope.ServiceProvider.GetRequiredService<IProjectionManager>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        _failures.OnClear = cancel ? cts.Cancel : () => throw new InvalidOperationException("Clear failed");
        Task RebuildAsync() => automatic ? PollAsync(services, cts.Token) : manager.RebuildAsync(Name, cts.Token);
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(RebuildAsync);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(RebuildAsync);
        }

        await db.SaveChangesAsync(_ct);
        var previous = await manager.GetStatusAsync(Name, _ct);
        Assert.Equal(1, previous!.Position);
        Assert.Equal(automatic ? 1 : 2, previous.Version);
        Assert.Equal(ProjectionState.Active, previous.State);
        Assert.Null(previous.RebuildStartedAt);
        Assert.Null(previous.RebuildCompletedAt);
        Assert.Equal(100, await db.Set<View>().SumAsync(v => v.Total, _ct));

        _failures.OnClear = null;
        if (!automatic)
        {
            await manager.RebuildAsync(Name, _ct);
        }
        // A new daemon retries the version mismatch or resumes the committed manual reset.
        await using var restarted = BuildServices(provider);
        await PollAsync(restarted);
        await PollAsync(restarted);
        var rebuilt = await manager.GetStatusAsync(Name, _ct);
        Assert.Equal(2, _failures.Clears);
        Assert.Equal(ProjectionState.Active, rebuilt!.State);
        Assert.Equal(1, rebuilt.Position);
        Assert.Equal(2, rebuilt.Version);
        Assert.NotNull(rebuilt.RebuildCompletedAt);
        Assert.Equal(1, await db.Set<View>().Select(v => v.Total).SingleAsync(_ct));
    }

    [Fact]
    public async Task Manual_rebuild_commits_all_tenant_resets_together_with_the_clear()
    {
        await using var services = BuildServices("sqlite", perTenant: true);
        await using var scope = services.CreateAsyncScope();
        var db = await InitializeStoreAsync(scope.ServiceProvider);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        db.Streams.StartStream("work", Guid.NewGuid(), first, events: [new Work(1)]);
        await db.SaveChangesAsync(_ct);
        await PollAsync(services);
        // This tenant does not have a checkpoint when the rebuild starts.
        db.Streams.StartStream("work", Guid.NewGuid(), second, events: [new Work(2)]);
        await db.SaveChangesAsync(_ct);

        var manager = scope.ServiceProvider.GetRequiredService<IProjectionManager>();
        _failures.OnClear = () => throw new InvalidOperationException("Clear failed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RebuildAsync(Name, _ct));
        var previous = await db.Set<DbProjectionStatus>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(first, previous.TenantId);
        Assert.Equal(1, previous.Position);
        Assert.Equal(1, await db.Set<View>().Select(v => v.Total).SingleAsync(_ct));

        _failures.OnClear = null;
        await manager.RebuildAsync(Name, _ct);
        var statuses = await db.Set<DbProjectionStatus>().AsNoTracking().ToListAsync(_ct);
        Assert.Equal(2, statuses.Count);
        Assert.All(statuses, status =>
        {
            Assert.Equal(ProjectionState.Rebuilding, status.State);
            Assert.Equal(0, status.Position);
        });
        Assert.False(await db.Set<View>().AnyAsync(_ct));
        await PollAsync(services);
        await PollAsync(services);
        Assert.Equal(3, await db.Set<View>().SumAsync(v => v.Total, _ct));
        Assert.Equal(2, _failures.Clears);
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task New_tenant_during_global_clear_is_processed_after_the_rebuild(string provider)
    {
        IDistributedLockProvider locks = provider == "postgres"
            ? new PostgresDistributedSynchronizationProvider(postgres.ConnectionString)
            : new SqlDistributedSynchronizationProvider(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
                sqlServer.ConnectionString) { InitialCatalog = _database }.ConnectionString);
        await using var services = BuildServices(provider, perTenant: true, locks);
        await using var scope = services.CreateAsyncScope();
        var db = await InitializeStoreAsync(scope.ServiceProvider);
        var tenant = Guid.NewGuid();
        var stream = Guid.NewGuid();
        var manager = scope.ServiceProvider.GetRequiredService<IProjectionManager>();
        _failures.BeforeClear = async ct =>
        {
            // The manager has already discovered and locked all known tenants.
            db.Streams.StartStream("work", stream, tenant, events: [new Work(7)]);
            await db.SaveChangesAsync(ct);
            await PollAsync(services, ct);
        };

        await manager.RebuildAsync(Name, _ct);
        await PollAsync(services);
        await PollAsync(services);
        var checkpoint = await db.Set<DbProjectionStatus>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(tenant, checkpoint.TenantId);
        Assert.Equal(1, checkpoint.Position);
        Assert.Equal(ProjectionState.Active, checkpoint.State);
        var row = Assert.Single(await db.Set<View>().AsNoTracking().ToListAsync(_ct));
        Assert.Equal(stream, row.Id);
        Assert.Equal(7, row.Total);
    }

    private async Task<Store> InitializeStoreAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<Store>();
        if (db.Database.IsSqlite())
        {
            // Keep the shared in-memory database alive across the daemon and manager scopes.
            await db.Database.OpenConnectionAsync(_ct);
        }
        await db.Database.EnsureCreatedAsync(_ct);
        return db;
    }

    private Task PollAsync(ServiceProvider services, CancellationToken? ct = null) =>
        services.GetRequiredService<ProjectionDaemon<Store>>()
            .ProcessProjectionAsync(services.GetRequiredService<ProjectionRegistration>(), ct ?? _ct);

    private ServiceProvider BuildServices(
        string provider, bool perTenant = false, IDistributedLockProvider? lockProvider = null)
    {
        var locks = Substitute.For<IDistributedLockProvider>();
        var gate = Substitute.For<IDistributedLock>();
        var handle = Substitute.For<IDistributedSynchronizationHandle>();
        gate.TryAcquireAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IDistributedSynchronizationHandle?>(handle));
        gate.AcquireAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(handle));
        locks.CreateLock(Arg.Any<string>()).Returns(gate);

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(_failures)
            .AddDbContext<Store>(o =>
            {
                switch (provider)
                {
                    case "postgres":
                        o.UseNpgsql(new Npgsql.NpgsqlConnectionStringBuilder(postgres.ConnectionString)
                            { Database = _database }.ConnectionString);
                        break;
                    case "sqlserver":
                        o.UseSqlServer(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(sqlServer.ConnectionString)
                            { InitialCatalog = _database }.ConnectionString);
                        break;
                    case "sqlite":
                        o.UseSqlite($"Data Source={_database};Mode=Memory;Cache=Shared;Pooling=False;Default Timeout=1");
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(provider));
                }
            })
            .AddEventStore(builder =>
            {
                builder.ExistingDbContext<Store>();
                builder.AddEvent<Work>("work");
                builder.AddEvent<Other>("other");
                builder.AddProjection<Store, Projection, View>(ProjectionMode.Eventual, o =>
                {
                    o.Name(Name);
                    o.IncludeStreamType("work");
                    o.Handles<Work>();
                });
                builder.AddProjectionDaemon<Store>(_ => lockProvider ?? locks, o =>
                {
                    o.CheckpointScope = perTenant ? CheckpointScope.Tenant : CheckpointScope.Global;
                    o.AutoRebuildOnVersionChange = !perTenant;
                });
            })
            .BuildServiceProvider();
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            if (Database.IsNpgsql()) Postgres.ModelBuilderExtensions.UseEventStore(b);
            else if (Database.IsSqlServer()) SqlServer.ModelBuilderExtensions.UseEventStore(b);
            else Sqlite.ModelBuilderExtensions.UseEventStore(b);
            b.Entity<View>().HasKey(x => x.Id);
        }
    }

    private sealed record Work(int Number);
    private sealed record Other;
    private sealed class View
    {
        public Guid Id { get; set; }
        public int Total { get; set; }
    }

    private sealed class Failures
    {
        public int? Event { get; set; }
        public Func<CancellationToken, Task>? BeforeClear { get; set; }
        public Action? OnClear { get; set; }
        public int Clears { get; set; }
    }

    [ProjectionVersion(2)]
    private sealed class Projection : IProjection<View>
    {
        public static Task Evolve(View view, IEvent @event, IProjectionContext context, CancellationToken ct)
        {
            var number = ((Work)@event.Data).Number;
            if (context.Services.GetRequiredService<Failures>().Event == number)
            {
                throw new InvalidOperationException($"Failed {number}");
            }
            view.Id = @event.StreamId;
            view.Total += number;
            return Task.CompletedTask;
        }

        public static async Task ClearAsync(IProjectionContext context, CancellationToken ct)
        {
            var failures = context.Services.GetRequiredService<Failures>();
            failures.Clears++;
            if (failures.BeforeClear is { } beforeClear)
            {
                await beforeClear(ct);
            }
            await context.DbContext.Set<View>().ExecuteDeleteAsync(ct);
            failures.OnClear?.Invoke();
            ct.ThrowIfCancellationRequested();
        }
    }
}
