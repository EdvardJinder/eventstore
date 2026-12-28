using System.Text.Json;
using EventStoreCore.Abstractions;
using EventStoreCore.Sqlite;
using Medallion.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class EntityOutboxContextTests : IAsyncLifetime
{
    private const string Subscription = "deliver";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly SqliteConnection _billing = new("Data Source=:memory:");
    private readonly SqliteConnection _reports = new("Data Source=:memory:");
    private readonly List<int> _delivered = [];

    public async ValueTask InitializeAsync()
    {
        await _billing.OpenAsync(_ct);
        await _reports.OpenAsync(_ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _billing.DisposeAsync();
        await _reports.DisposeAsync();
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Each_dispatcher_uses_its_own_reader_and_checkpoint(
        bool reportsFirst, bool runBilling, bool runReports)
    {
        var services = CreateServices();
        if (reportsFirst) AddReports(services);
        AddBilling(services);
        if (!reportsFirst) AddReports(services);
        if (runBilling) services.AddEntityOutboxDaemon<Billing>();
        if (runReports) services.AddEntityOutboxDaemon<Reports>();
        await using var root = Build(services);
        await SeedAsync(root);

        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var reader = Assert.Single(sp.GetServices<IOutboxReader>());
        var message = Assert.Single(await reader.ReadAsync(0, ct: _ct));
        Assert.Equal(new Created(reportsFirst ? 2 : 1), message.Data);

        var hosted = root.GetServices<IHostedService>().ToArray();
        Assert.Equal(runBilling && runReports ? 2 : 1, hosted.Length);
        if (runBilling)
        {
            Assert.Contains(root.GetRequiredService<EntityOutboxDaemon<Billing>>(), hosted);
            Assert.Equal(1, await DispatchAsync<Billing>(root));
            Assert.Equal(0, await DispatchAsync<Billing>(root));
        }
        if (runReports)
        {
            Assert.Contains(root.GetRequiredService<EntityOutboxDaemon<Reports>>(), hosted);
            Assert.Equal(1, await DispatchAsync<Reports>(root));
            Assert.Equal(0, await DispatchAsync<Reports>(root));
        }

        int[] expected = runBilling && runReports ? [1, 2] : runBilling ? [1] : [2];
        Assert.Equal(expected, _delivered);
        Assert.Equal(runBilling ? 1L : null, await PositionAsync<Billing>(sp));
        Assert.Equal(runReports ? 1L : null, await PositionAsync<Reports>(sp));
        var manager = Assert.Single(sp.GetServices<IOutboxSubscriptionManager>());
        IOutboxSubscriptionManager first = runBilling
            ? sp.GetRequiredService<EntityOutboxManager<Billing>>()
            : sp.GetRequiredService<EntityOutboxManager<Reports>>();
        Assert.Same(first, manager);
    }

    [Fact]
    public async Task Managers_can_pause_and_replay_the_same_subscription_independently()
    {
        var services = CreateServices();
        AddBilling(services);
        AddReports(services);
        services.AddEntityOutboxDaemon<Reports>();
        services.AddEntityOutboxDaemon<Billing>();
        await using var root = Build(services);
        await SeedAsync(root);
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var reports = sp.GetRequiredService<EntityOutboxManager<Reports>>();
        var billing = sp.GetRequiredService<EntityOutboxManager<Billing>>();
        Assert.Same(reports, sp.GetRequiredService<IOutboxSubscriptionManager>());

        await DispatchAsync<Billing>(root);
        await DispatchAsync<Reports>(root);
        await billing.PauseAsync(Subscription, _ct);
        await reports.ReplayAsync(Subscription, startSequence: 1, ct: _ct);
        Assert.Equal(SubscriptionState.Paused, (await billing.GetStatusAsync(Subscription, _ct))!.State);
        Assert.Equal(1, await PositionAsync<Billing>(sp));
        Assert.Equal(0, await PositionAsync<Reports>(sp));
        Assert.Equal(0, await DispatchAsync<Billing>(root));
        Assert.Equal(1, await DispatchAsync<Reports>(root));

        await using var next = root.CreateAsyncScope();
        var nextBilling = next.ServiceProvider.GetRequiredService<EntityOutboxManager<Billing>>();
        Assert.NotSame(billing, nextBilling);
        await nextBilling.ResumeAsync(Subscription, _ct);
        await nextBilling.ReplayAsync(Subscription, startSequence: 1, ct: _ct);
        Assert.Equal(0, await PositionAsync<Billing>(sp));
        Assert.Equal(1, await PositionAsync<Reports>(sp));
        Assert.Equal(1, await DispatchAsync<Billing>(root));
        Assert.Equal(0, await DispatchAsync<Reports>(root));
        Assert.Equal([1, 2, 2, 1], _delivered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Healthy_context_cannot_hide_a_dead_letter_even_after_restart(bool restart)
    {
        ServiceProvider CreateRoot()
        {
            var services = CreateServices();
            AddBilling(services);
            AddReports(services);
            services.AddEntityOutboxDaemon<Billing>(o => o.MaxRetryAttempts = 1);
            services.AddEntityOutboxDaemon<Reports>();
            return Build(services);
        }

        await using var original = CreateRoot();
        await SeedAsync(original);
        await using (var seed = original.CreateAsyncScope())
        {
            var billing = seed.ServiceProvider.GetRequiredService<Billing>();
            await billing.Set<DbOutboxMessage>().ExecuteUpdateAsync(
                update => update.SetProperty(message => message.Data, "{"), _ct);
        }
        Assert.Equal(0, await DispatchAsync<Billing>(original));

        await using var restarted = restart ? CreateRoot() : null;
        var root = restarted ?? original;
        if (restart) Assert.Equal(0, await DispatchAsync<Billing>(root));
        Assert.Equal(1, await DispatchAsync<Reports>(root));

        var monitor = root.GetRequiredService<DaemonHealthMonitor>();
        var report = monitor.CheckHealth(TimeSpan.FromMinutes(1));
        Assert.Equal(DaemonHealthStatus.Unhealthy, report.Status);
        Assert.Equal(2, report.Entries.Count);
        Assert.Equal(typeof(Billing).FullName, Assert.Single(report.Entries, x => x.IsFaulted).DbContextName);
        Assert.Equal(typeof(Reports).FullName, Assert.Single(report.Entries, x => !x.IsFaulted).DbContextName);
        Assert.All(report.Entries, x => Assert.Equal(Subscription, x.Identity));

        await using var scope = root.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<EntityOutboxManager<Billing>>();
        Assert.Equal(SubscriptionState.DeadLettered, (await manager.GetStatusAsync(Subscription, _ct))!.State);
        await manager.SkipFailedEventAsync(Subscription, _ct);
        Assert.Equal(0, await DispatchAsync<Billing>(root));
        Assert.Equal(DaemonHealthStatus.Healthy, monitor.CheckHealth(TimeSpan.FromMinutes(1)).Status);
    }

    [Fact]
    public async Task Empty_queue_does_not_clear_a_persisted_retryable_failure()
    {
        var services = CreateServices();
        AddBilling(services);
        services.AddEntityOutboxDaemon<Billing>();
        await using var root = Build(services);
        await using var seed = root.CreateAsyncScope();
        var billing = seed.ServiceProvider.GetRequiredService<Billing>();
        await billing.Database.EnsureCreatedAsync(_ct);
        billing.Add(new DbOutboxSubscription
        {
            SubscriptionAssemblyQualifiedName = Subscription,
            State = SubscriptionState.Faulted,
            FailedEventSequence = 1,
            LastError = "diagnostic trace"
        });
        await billing.SaveChangesAsync(_ct);

        Assert.Equal(0, await DispatchAsync<Billing>(root));
        var report = root.GetRequiredService<DaemonHealthMonitor>().CheckHealth(TimeSpan.FromMinutes(1));
        Assert.Equal(DaemonHealthStatus.Unhealthy, report.Status);
        Assert.Equal("Faulted", Assert.Single(report.Entries).LastError);
    }

    [Fact]
    public async Task Application_defaults_are_preserved_and_are_not_used_for_dispatch()
    {
        var reader = Substitute.For<IOutboxReader>();
        var manager = Substitute.For<IOutboxSubscriptionManager>();
        var services = CreateServices().AddSingleton(reader).AddSingleton(manager);
        AddBilling(services);
        AddReports(services);
        services.AddEntityOutboxDaemon<Reports>();
        await using var root = Build(services);
        await SeedAsync(root);
        await using var scope = root.CreateAsyncScope();
        Assert.Same(reader, scope.ServiceProvider.GetRequiredService<IOutboxReader>());
        Assert.Same(manager, scope.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>());
        Assert.Equal(1, await DispatchAsync<Reports>(root));
        Assert.Equal([2], _delivered);
    }

    private void AddBilling(IServiceCollection services) =>
        AddOutbox<Billing>(services, _billing, JsonNamingPolicy.SnakeCaseLower);

    private void AddReports(IServiceCollection services) =>
        AddOutbox<Reports>(services, _reports, JsonNamingPolicy.KebabCaseLower);

    private static void AddOutbox<T>(IServiceCollection services, SqliteConnection connection, JsonNamingPolicy policy)
        where T : Store
    {
        services.AddDbContext<T>(o => o.UseSqlite(connection));
        services.AddEntityOutbox<T>(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = policy;
            o.AddEvent<Created>("created");
            o.For<Item>().On(c => c.Added(row => new Created(row.Entity.Id)));
        });
    }

    private IServiceCollection CreateServices()
    {
        var gate = Substitute.For<IDistributedLock>();
        gate.AcquireAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(Substitute.For<IDistributedSynchronizationHandle>()));
        var locks = Substitute.For<IDistributedLockProvider>();
        locks.CreateLock(Arg.Any<string>()).Returns(gate);
        return new ServiceCollection().AddLogging()
            .AddSingleton(locks)
            .AddSingleton(_delivered)
            .AddOutboxSubscription<Sink>(o => o.Name = Subscription);
    }

    private static ServiceProvider Build(IServiceCollection services) =>
        services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    private async Task SeedAsync(ServiceProvider root)
    {
        await using var scope = root.CreateAsyncScope();
        await SeedAsync(scope.ServiceProvider.GetRequiredService<Billing>(), 1);
        await SeedAsync(scope.ServiceProvider.GetRequiredService<Reports>(), 2);
    }

    private async Task SeedAsync(Store db, int id)
    {
        await db.Database.EnsureCreatedAsync(_ct);
        db.Add(new Item { Id = id });
        await db.SaveChangesAsync(_ct);
    }

    private async Task<int> DispatchAsync<T>(ServiceProvider root) where T : Store
    {
        await using var handler = root.CreateAsyncScope();
        await using var checkpoint = root.CreateAsyncScope();
        return await root.GetRequiredService<EntityOutboxDaemon<T>>().ProcessNextBatchAsync(
            checkpoint, handler.ServiceProvider.GetRequiredService<Sink>(), CheckpointScopeKey.Global, _ct);
    }

    private Task<long?> PositionAsync<T>(IServiceProvider sp) where T : Store =>
        sp.GetRequiredService<T>().Set<DbOutboxSubscription>().Select(x => (long?)x.Sequence).SingleOrDefaultAsync(_ct);

    private sealed class Item { public int Id { get; set; } }
    private sealed record Created(int ItemId);
    private sealed class Sink(List<int> delivered) : IOutboxSubscription
    {
        public Task Handle(IOutboxEvent @event, CancellationToken ct)
        {
            delivered.Add(((Created)@event.Data).ItemId);
            return Task.CompletedTask;
        }
    }

    private abstract class Store(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.UseEntityOutbox();
            builder.Entity<Item>();
        }
    }

    private sealed class Billing(DbContextOptions<Billing> options) : Store(options);
    private sealed class Reports(DbContextOptions<Reports> options) : Store(options);
}
