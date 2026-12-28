using EventStoreCore.Abstractions;
using EventStoreCore.Sqlite;
using Medallion.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class ProjectionMaterializationTests : IAsyncLifetime
{
    // Keep the database alive, but let the batch and the fault writer use separate connections.
    private readonly SqliteConnection _connection = new(
        $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False;Default Timeout=1");
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly IDaemonFaultObserver _observer = Substitute.For<IDaemonFaultObserver>();

    public async ValueTask InitializeAsync() => await _connection.OpenAsync(_ct);
    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    [Fact]
    public async Task Reused_manager_sees_a_resume_by_another_scope()
    {
        await using var services = BuildServices(ProjectionMode.Eventual, typed: true);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        AddStream(db, Row());
        await db.SaveChangesAsync(_ct);
        await PollAsync(services);

        var manager = scope.ServiceProvider.GetRequiredService<IProjectionManager>();
        await manager.PauseAsync("work-view", _ct);
        await using (var other = services.CreateAsyncScope())
        {
            await other.ServiceProvider.GetRequiredService<IProjectionManager>().ResumeAsync("work-view", _ct);
        }

        await manager.PauseAsync("work-view", _ct);
        Assert.Equal(ProjectionState.Paused, await db.Set<DbProjectionStatus>().Select(x => x.State).SingleAsync(_ct));
    }

    [Theory]
    [InlineData(ProjectionMode.Eventual, QueryTrackingBehavior.NoTracking)]
    [InlineData(ProjectionMode.Eventual, QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    [InlineData(ProjectionMode.Inline, QueryTrackingBehavior.NoTracking)]
    [InlineData(ProjectionMode.Inline, QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public async Task Tracking_default_preserves_existing_views_and_position(
        ProjectionMode mode, QueryTrackingBehavior tracking)
    {
        await using var services = BuildServices(mode, typed: true, tracking: tracking);
        var streamId = Guid.NewGuid();
        for (var i = 1; i <= 2; i++)
        {
            await using var write = services.CreateAsyncScope();
            var db = write.ServiceProvider.GetRequiredService<Store>();
            await db.Database.EnsureCreatedAsync(_ct);
            if (i == 1)
            {
                db.Streams.StartStream(streamId, events: [new Work(), new Work()]);
            }
            else
            {
                var stream = await db.Set<DbStream>().AsTracking().SingleAsync(_ct);
                var next = Row();
                next.Version = ++stream.CurrentVersion;
                stream.Events.Add(next);
            }

            await db.SaveChangesAsync(_ct);
            Assert.Equal(tracking, db.ChangeTracker.QueryTrackingBehavior);
            if (mode == ProjectionMode.Eventual) await PollAsync(services);
        }

        await using var check = services.CreateAsyncScope();
        var store = check.ServiceProvider.GetRequiredService<Store>();
        Assert.Equal(3, await store.Set<View>().Select(x => x.Count).SingleAsync(_ct));
        Assert.Equal(3, await store.Set<DbProjectionStatus>().Select(x => x.Position).SingleAsync(_ct));
        if (mode == ProjectionMode.Eventual)
        {
            await check.ServiceProvider.GetRequiredService<IProjectionManager>().PauseAsync("work-view", _ct);
            Assert.Equal(ProjectionState.Paused, await store.Set<DbProjectionStatus>().Select(x => x.State).SingleAsync(_ct));
        }
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public async Task Tracking_default_does_not_hide_projection_fault(QueryTrackingBehavior tracking)
    {
        await using var services = BuildServices(ProjectionMode.Eventual, typed: true, tracking: tracking);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        AddStream(db, Row("work", 2, "{"));
        await db.SaveChangesAsync(_ct);
        await Assert.ThrowsAsync<EventMaterializationException>(() => PollAsync(services));
        var status = await db.Set<DbProjectionStatus>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(ProjectionState.Faulted, status.State);
        Assert.Equal(1, status.FailedEventSequence);
    }

    [Theory]
    [InlineData("work", 1, "{}", true, "No schema upcaster")]
    [InlineData("work", 3, "{}", false, "newer than configured")]
    [InlineData("alias", 2, "{", true, "Could not deserialize")]
    [InlineData("legacy", 1, "{}", false, "Could not upcast")]
    [InlineData("work", 2, "null", false, "Could not deserialize")]
    [InlineData("", 1, "{", true, "Could not deserialize")]
    public async Task Known_event_failure_faults_the_projection(
        string name, int version, string data, bool typed, string error)
    {
        await using var services = BuildServices(ProjectionMode.Eventual, typed);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        AddStream(db, Row(name, version, data), Row());
        await db.SaveChangesAsync(_ct);

        var failure = await Assert.ThrowsAsync<EventMaterializationException>(() => PollAsync(services));
        Assert.Contains(error, failure.Message);
        var status = await db.Set<DbProjectionStatus>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(ProjectionState.Faulted, status.State);
        Assert.Equal(0, status.Position);
        Assert.Equal(1, status.FailedEventSequence);
        Assert.Contains(error, status.LastError);
        Assert.Empty(await db.Set<View>().ToListAsync(_ct));
        await _observer.Received(1).OnFaultAsync(
            Arg.Is<DaemonFaultNotification>(n => n.FailedSequence == 1 && n.Exception == failure), _ct);
    }

    [Fact]
    public async Task Throwing_upcaster_rolls_back_the_batch_and_retry_replays_from_the_last_commit()
    {
        var broken = true;
        await using var services = BuildServices(ProjectionMode.Eventual, typed: true,
            json => broken ? throw new InvalidOperationException("Bad payload") : json);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        AddStream(db, Row());
        await db.SaveChangesAsync(_ct);
        await PollAsync(services);

        AddStream(db, Row(), Row("work", 1), Row());
        await db.SaveChangesAsync(_ct);
        var failure = await Assert.ThrowsAsync<EventMaterializationException>(() => PollAsync(services));
        Assert.Equal("Bad payload", failure.InnerException?.Message);
        var status = await db.Set<DbProjectionStatus>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(ProjectionState.Faulted, status.State);
        Assert.Equal(1, status.Position);
        Assert.Equal(3, status.FailedEventSequence);
        Assert.Equal(1, await db.Set<View>().SumAsync(x => x.Count, _ct));

        broken = false;
        await scope.ServiceProvider.GetRequiredService<IProjectionManager>().RetryFailedEventAsync("work-view", _ct);
        await PollAsync(services);
        await PollAsync(services);
        var retry = await db.Set<DbProjectionStatus>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(ProjectionState.Active, retry.State);
        Assert.Equal(4, retry.Position);
        Assert.Null(retry.FailedEventSequence);
        Assert.Null(retry.LastError);
        var counts = await db.Set<View>().OrderBy(x => x.Count).Select(x => x.Count).ToArrayAsync(_ct);
        Assert.Equal([1, 3], counts);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Inline_failure_aborts_save_without_writing_a_checkpoint(bool typed, bool synchronous)
    {
        await using var services = BuildServices(ProjectionMode.Inline, typed,
            _ => throw new InvalidOperationException("Bad payload"));
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        var invalid = typed ? Row("work", 1) : Row("work", 2, "{");
        AddStream(db, Row(), invalid);

        var failure = synchronous
            ? Assert.Throws<EventMaterializationException>(() => db.SaveChanges())
            : await Assert.ThrowsAsync<EventMaterializationException>(() => db.SaveChangesAsync(_ct));
        Assert.Same(invalid, failure.DbEvent);
        await using var check = services.CreateAsyncScope();
        var persisted = check.ServiceProvider.GetRequiredService<Store>();
        Assert.False(await persisted.Events.AnyAsync(_ct));
        Assert.False(await persisted.Set<View>().AnyAsync(_ct));
        Assert.False(await persisted.Set<DbProjectionStatus>().AnyAsync(_ct));
    }

    [Fact]
    public async Task Inline_retry_in_the_same_context_applies_each_stream_once()
    {
        await using var services = BuildServices(ProjectionMode.Inline, typed: true);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        var invalid = Row(data: "{");
        AddStream(db, Row());
        AddStream(db, invalid);

        await Assert.ThrowsAsync<EventMaterializationException>(() => db.SaveChangesAsync(_ct));
        invalid.Data = "{}";
        await db.SaveChangesAsync(_ct);

        var views = await db.Set<View>().AsNoTracking().ToListAsync(_ct);
        Assert.Equal(2, views.Count);
        Assert.All(views, view => Assert.Equal(1, view.Count));
        Assert.Equal(2, await db.Set<DbProjectionStatus>().Select(x => x.Position).SingleAsync(_ct));
    }

    [Theory]
    [InlineData(ProjectionMode.Inline, true)]
    [InlineData(ProjectionMode.Inline, false)]
    [InlineData(ProjectionMode.Eventual, true)]
    [InlineData(ProjectionMode.Eventual, false)]
    public async Task Unresolvable_type_is_still_skipped(ProjectionMode mode, bool typed)
    {
        await using var services = BuildServices(mode, typed);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        AddStream(db, Row("removed"), Row());
        await db.SaveChangesAsync(_ct);
        if (mode == ProjectionMode.Eventual)
        {
            await PollAsync(services);
        }

        var status = await db.Set<DbProjectionStatus>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(ProjectionState.Active, status.State);
        Assert.Equal(2, status.Position);
        Assert.Equal(1, await db.Set<View>().Select(x => x.Count).SingleAsync(_ct));
    }

    private ServiceProvider BuildServices(ProjectionMode mode, bool typed, Func<string, string>? upcast = null,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll)
    {
        var locks = Substitute.For<IDistributedLockProvider>();
        var gate = Substitute.For<IDistributedLock>();
        var handle = Substitute.For<IDistributedSynchronizationHandle>();
        gate.TryAcquireAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IDistributedSynchronizationHandle?>(handle));
        locks.CreateLock(Arg.Any<string>()).Returns(gate);

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(_observer)
            .AddDbContext<Store>(o => o.UseSqlite(_connection.ConnectionString).UseQueryTrackingBehavior(tracking))
            .AddEventStore(builder =>
            {
                builder.ExistingDbContext<Store>();
                builder.AddEvent<Work>("work", 2, e =>
                {
                    e.AddAlias("alias");
                    e.AddUpcaster("legacy", _ => throw new InvalidOperationException("Old payload"));
                    if (upcast != null)
                    {
                        e.AddUpcaster(1, 2, upcast);
                    }
                });
                builder.AddProjection<Store, Projection, View>(mode, o =>
                {
                    o.Name("work-view");
                    if (typed)
                    {
                        o.Handles<Work>();
                    }
                    else
                    {
                        o.IgnoreUnknown();
                    }
                });
                builder.AddProjectionDaemon<Store>(_ => locks);
            })
            .BuildServiceProvider();
    }

    private Task PollAsync(ServiceProvider services) =>
        services.GetRequiredService<ProjectionDaemon<Store>>()
            .ProcessProjectionAsync(services.GetRequiredService<ProjectionRegistration>(), _ct);

    private static DbEvent Row(string name = "work", int version = 2, string data = "{}") => new()
    {
        EventId = Guid.NewGuid(),
        Type = name == "" ? typeof(Work).AssemblyQualifiedName! : "Removed.Type, Removed",
        TypeName = name,
        SchemaVersion = version,
        Data = data
    };

    private static void AddStream(Store db, params DbEvent[] events)
    {
        for (var i = 0; i < events.Length; i++)
        {
            events[i].Version = i + 1;
        }

        db.Add(new DbStream { Id = Guid.NewGuid(), CurrentVersion = events.Length, Events = events });
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.UseEventStore();
            builder.Entity<View>().HasKey(x => x.Id);
        }
    }

    private sealed record Work;
    private sealed class View
    {
        public Guid Id { get; set; }
        public int Count { get; set; }
    }

    private sealed class Projection : IProjection<View>
    {
        public static Task Evolve(View view, IEvent @event, IProjectionContext context, CancellationToken ct)
        {
            view.Id = @event.StreamId;
            view.Count++;
            return Task.CompletedTask;
        }

        public static Task ClearAsync(IProjectionContext context, CancellationToken ct) => Task.CompletedTask;
    }
}
