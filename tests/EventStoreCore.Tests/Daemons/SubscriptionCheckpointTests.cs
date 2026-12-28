using EventStoreCore.Abstractions;
using EventStoreCore.Sqlite;
using Medallion.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class SubscriptionCheckpointTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FakeTimeProvider _clock = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _connection.OpenAsync(_ct);
    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    [Fact]
    public async Task Reused_manager_sees_a_resume_by_another_scope()
    {
        await using var services = BuildServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, [new Accepted()]);
        await RunBatchAsync(services);

        var manager = scope.ServiceProvider.GetRequiredService<ISubscriptionManager>();
        await manager.PauseAsync("deliver", _ct);
        await using (var other = services.CreateAsyncScope())
        {
            await other.ServiceProvider.GetRequiredService<ISubscriptionManager>().ResumeAsync("deliver", _ct);
        }

        await manager.PauseAsync("deliver", _ct);
        Assert.Equal(SubscriptionState.Paused, await db.Set<DbSubscription>().Select(x => x.State).SingleAsync(_ct));
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public async Task Tracking_default_does_not_change_checkpoint_or_pause(QueryTrackingBehavior tracking)
    {
        await using var services = BuildServices(batchSize: 1, tracking: tracking);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, [new Accepted(), new Accepted()]);
        Assert.Equal(1, await RunBatchAsync(services));
        Assert.Equal(1, await RunBatchAsync(services));
        Assert.Equal(0, await RunBatchAsync(services));
        Assert.Equal([1L, 2L], services.GetRequiredService<Sink>().Attempts);

        await scope.ServiceProvider.GetRequiredService<ISubscriptionManager>().PauseAsync("deliver", _ct);
        var checkpoint = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(2, checkpoint.Sequence);
        Assert.Equal(SubscriptionState.Paused, checkpoint.State);
        Assert.Equal(tracking, db.ChangeTracker.QueryTrackingBehavior);
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(2, 10, false)]
    public async Task Failed_save_leaves_the_event_for_retry(int conflict, int frequency, bool manualRetry)
    {
        await using var services = BuildServices(frequency: frequency);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, [new Accepted(), new Accepted(), new Accepted()]);
        // The handler returns normally. Its insert fails only when the daemon saves.
        db.Add(new Delivery { Id = conflict });
        await db.SaveChangesAsync(_ct);

        var processed = await RunBatchAsync(services);
        var fault = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(SubscriptionState.Faulted, fault.State);
        Assert.Equal(conflict, fault.FailedEventSequence);
        Assert.Equal(conflict - 1, fault.Sequence);
        Assert.Equal(conflict - 1, processed);
        Assert.Equal(1, fault.AttemptCount);

        await db.Set<Delivery>().Where(x => x.Id == conflict).ExecuteDeleteAsync(_ct);
        if (manualRetry)
        {
            await scope.ServiceProvider.GetRequiredService<ISubscriptionManager>().RetryFailedEventAsync("deliver", _ct);
        }
        else
        {
            Assert.Equal(0, await RunBatchAsync(services));
            _clock.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(4 - conflict, await RunBatchAsync(services));
        Assert.Equal(0, await RunBatchAsync(services));
        var active = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(SubscriptionState.Active, active.State);
        Assert.Equal(3, active.Sequence);
        Assert.Null(active.FailedEventSequence);
        Assert.Equal(0, active.AttemptCount);
        var delivered = await db.Set<Delivery>().OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(_ct);
        Assert.Equal([1L, 2L, 3L], delivered);
        long[] attempts = conflict == 1 ? [1, 1, 2, 3] : [1, 2, 2, 3];
        Assert.Equal(attempts, services.GetRequiredService<Sink>().Attempts);
    }

    [Theory]
    [InlineData("logical", 500)]
    [InlineData("clr", 1)]
    [InlineData("skip", 1)]
    [InlineData("custom", 1)]
    public async Task Skipped_batch_reaches_the_next_matching_event(string mode, int size)
    {
        var unknown = new List<long>();
        await using var services = BuildServices(options =>
        {
            switch (mode)
            {
                case "logical":
                    options.IncludeLogicalEventType("accepted");
                    break;
                case "clr":
                    options.IncludeEventType<Accepted>();
                    break;
                case "skip":
                    options.UnknownEventPolicy = UnknownEventPolicy.Skip;
                    break;
                case "custom":
                    options.HandleUnknown((e, _) =>
                    {
                        unknown.Add(e.Sequence);
                        return ValueTask.CompletedTask;
                    });
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }, batchSize: size);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        var events = Enumerable.Range(0, size).Select(_ => (object)new Other()).Append(new Accepted());
        await SeedAsync(db, events.ToArray());
        if (mode is "skip" or "custom")
        {
            await MakeFirstEventUnknownAsync(db);
        }

        Assert.Equal(size, await RunBatchAsync(services));
        var checkpoint = await db.Set<DbSubscription>().AsNoTracking().SingleOrDefaultAsync(_ct);
        Assert.NotNull(checkpoint);
        Assert.Equal(size, checkpoint.Sequence);
        Assert.Empty(services.GetRequiredService<Sink>().Attempts);
        Assert.Equal(1, await RunBatchAsync(services));
        Assert.Equal(0, await RunBatchAsync(services));
        Assert.Equal(size + 1, await db.Set<DbSubscription>().Select(x => x.Sequence).SingleAsync(_ct));
        Assert.Equal([size + 1L], services.GetRequiredService<Sink>().Attempts);
        Assert.Equal(mode == "custom" ? [1L] : Array.Empty<long>(), unknown);
    }

    [Fact]
    public async Task Filtered_tail_is_persisted_even_between_checkpoint_intervals()
    {
        await using var services = BuildServices(o => o.IncludeEventType<Accepted>(), frequency: 10);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, [new Accepted(), new Other()]);

        Assert.Equal(2, await RunBatchAsync(services));
        Assert.Equal(2, await db.Set<DbSubscription>().Select(x => x.Sequence).SingleAsync(_ct));
        Assert.Equal(0, await RunBatchAsync(services));
        Assert.Equal([1L], services.GetRequiredService<Sink>().Attempts);
    }

    [Fact]
    public async Task Failed_save_after_a_skip_has_its_own_retry_budget_and_delay()
    {
        await using var services = BuildServices(o => o.IncludeEventType<Accepted>(), frequency: 10);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, [new Other(), new Accepted()]);
        // The first event previously failed but is now excluded by the filter.
        db.Add(new DbSubscription
        {
            SubscriptionAssemblyQualifiedName = "deliver",
            State = SubscriptionState.Faulted,
            FailedEventSequence = 1,
            AttemptCount = 2
        });
        db.Add(new Delivery { Id = 2 });
        await db.SaveChangesAsync(_ct);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            Assert.Equal(attempt == 1 ? 1 : 0, await RunBatchAsync(services));
            var status = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
            Assert.Equal(1, status.Sequence);
            Assert.Equal(2, status.FailedEventSequence);
            Assert.Equal(attempt, status.AttemptCount);
            Assert.Equal(attempt == 3 ? SubscriptionState.DeadLettered : SubscriptionState.Faulted, status.State);
            Assert.Equal(_clock.GetUtcNow(), status.LastAttemptAt);
            Assert.Equal(0, await RunBatchAsync(services));
            Assert.Equal(attempt, services.GetRequiredService<Sink>().Attempts.Count);
            _clock.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(UnknownEventPolicy.Fail, SubscriptionState.Faulted)]
    [InlineData(UnknownEventPolicy.Custom, SubscriptionState.Faulted)]
    [InlineData(UnknownEventPolicy.Quarantine, SubscriptionState.DeadLettered)]
    public async Task Unhandled_unknown_event_keeps_its_position(UnknownEventPolicy policy, SubscriptionState expected)
    {
        await using var services = BuildServices(o =>
        {
            o.UnknownEventPolicy = policy;
            if (policy == UnknownEventPolicy.Custom)
            {
                o.HandleUnknown((_, _) => throw new InvalidOperationException("Unknown handler failed"));
            }
        });
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, [new Other(), new Accepted()]);
        await MakeFirstEventUnknownAsync(db);

        Assert.Equal(0, await RunBatchAsync(services));
        var status = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(expected, status.State);
        Assert.Equal(0, status.Sequence);
        Assert.Equal(1, status.FailedEventSequence);
        Assert.Empty(services.GetRequiredService<Sink>().Attempts);
    }

    private ServiceProvider BuildServices(
        Action<SubscriptionRegistrationOptions>? configure = null, int batchSize = 500, int frequency = 1,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll)
    {
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(_clock)
            .AddDbContext<Store>(o => o.UseSqlite(_connection).UseQueryTrackingBehavior(tracking))
            .AddEventStore(builder =>
            {
                builder.ExistingDbContext<Store>();
                builder.AddEvent<Accepted>("accepted");
                builder.AddEvent<Other>("other");
                builder.AddSubscription<Sink>(o =>
                {
                    o.Name = "deliver";
                    configure?.Invoke(o);
                });
                builder.AddSubscriptionDaemon<Store>(_ => Substitute.For<IDistributedLockProvider>(), o =>
                {
                    o.BatchSize = batchSize;
                    o.CheckpointFrequency = frequency;
                });
            })
            .BuildServiceProvider();
    }

    private async Task SeedAsync(Store db, object[] events)
    {
        await db.Database.EnsureCreatedAsync(_ct);
        db.Streams.StartStream(Guid.NewGuid(), events: events);
        await db.SaveChangesAsync(_ct);
    }

    private Task MakeFirstEventUnknownAsync(Store db) =>
        db.Events.Where(e => e.Sequence == 1).ExecuteUpdateAsync(setters => setters
            .SetProperty(e => e.Type, "Missing").SetProperty(e => e.TypeName, "missing"), _ct);

    private async Task<int> RunBatchAsync(ServiceProvider services)
    {
        // Each poll must rely on the committed checkpoint, never the previous change tracker.
        await using var scope = services.CreateAsyncScope();
        return await services.GetRequiredService<SubscriptionDaemon<Store>>().ProcessNextBatchAsync(
            scope, services.GetRequiredService<SubscriptionRegistration>(), _ct, CheckpointScopeKey.Global);
    }

    private sealed record Accepted;
    private sealed record Other;
    private sealed class Delivery { public long Id { get; set; } }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseEventStore();
            modelBuilder.Entity<Delivery>().Property(x => x.Id).ValueGeneratedNever();
        }
    }

    private sealed class Sink : IScopedSubscription
    {
        public List<long> Attempts { get; } = [];

        public Task Handle(IEvent @event, CancellationToken ct) => throw new NotSupportedException();

        public Task HandleAsync(DbContext dbContext, IEvent @event, CancellationToken ct)
        {
            Attempts.Add(@event.Sequence);
            dbContext.Add(new Delivery { Id = @event.Sequence });
            return Task.CompletedTask;
        }
    }
}
