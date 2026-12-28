using EventStoreCore.Abstractions;
using EventStoreCore.Hangfire;
using EventStoreCore.Sqlite;
using Hangfire;
using Hangfire.MemoryStorage;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EventStoreCore.Tests;

[Collection(SchedulerTestCollection.Name)]
public sealed class SqliteSchedulerTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly List<Guid> _calls = [];
    private readonly MemoryStorage _jobs = new();

    public void Dispose() => _directory.Delete(recursive: true);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 1)]
    [InlineData(3, 10)]
    public async Task Hosted_daemon_commits_claims_and_skips_completed_actions_on_replay(int count, int frequency)
    {
        await using var root = BuildProvider(frequency);
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        var ids = await SeedAsync(db, count);

        await RunDaemonAsync(root);

        var checkpoint = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(SubscriptionState.Active, checkpoint.State);
        Assert.Equal(count, checkpoint.Sequence);
        Assert.Equal(0, checkpoint.AttemptCount);
        Assert.Equal(ids, _calls);
        Assert.Equal(count, _jobs.GetMonitoringApi().ScheduledCount());
        var claims = await db.Set<DbSchedulerEventApplication>().ToListAsync(_ct);
        Assert.Equal(count, claims.Count);
        Assert.All(claims, claim => Assert.NotNull(claim.CompletedAtUtc));

        var manager = scope.ServiceProvider.GetRequiredService<ISubscriptionManager>();
        await manager.ReplayAsync(checkpoint.SubscriptionAssemblyQualifiedName, startSequence: 1, ct: _ct);
        Assert.Equal(0, await db.Set<DbSubscription>().Select(x => x.Sequence).SingleAsync(_ct));
        await using var restarted = BuildProvider(frequency);
        await RunDaemonAsync(restarted);
        Assert.Equal(count, await db.Set<DbSubscription>().Select(x => x.Sequence).SingleAsync(_ct));
        Assert.Equal(ids, _calls);
        Assert.Equal(count, _jobs.GetMonitoringApi().ScheduledCount());
    }

    [Fact]
    public async Task Scoped_subscription_still_rolls_back_writes_from_a_failed_handler()
    {
        await using var root = BuildProvider();
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await SeedAsync(db, 1);

        var daemon = root.GetRequiredService<SubscriptionDaemon<Store>>();
        await using var batch = root.CreateAsyncScope();
        Assert.Equal(0, await daemon.ProcessNextBatchAsync(batch, new FailingSubscription(), _ct));
        var failed = await db.Set<DbSubscription>().SingleAsync(_ct);
        Assert.Contains("failed after save", failed.LastError);
        Assert.Equal(0, failed.Sequence);
        Assert.Empty(await db.Set<DbProjectionStatus>().ToListAsync(_ct));
    }

    [Fact]
    public async Task Pending_claim_stops_the_batch_until_a_restart_after_expiry()
    {
        await using var root = BuildProvider(frequency: 10);
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        var ids = await SeedAsync(db, 3);
        var claim = new DbSchedulerEventApplication
        {
            ProviderName = "Hangfire",
            RegistrationName = "timeout",
            EventId = ids[1],
            ClaimId = Guid.NewGuid(),
            CreatedAtUtc = DateTime.UtcNow
        };
        db.Add(claim);
        await db.SaveChangesAsync(_ct);

        await RunDaemonAsync(root);
        var checkpoints = db.Set<DbSubscription>().AsNoTracking();
        var waiting = await checkpoints.SingleAsync(_ct);
        Assert.Equal(1, waiting.Sequence);
        Assert.Equal(SubscriptionState.Active, waiting.State);
        Assert.Equal(0, waiting.AttemptCount);
        Assert.Equal([ids[0]], _calls);

        claim.CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10);
        await db.SaveChangesAsync(_ct);
        await using var restarted = BuildProvider(frequency: 10);
        await RunDaemonAsync(restarted);
        Assert.Equal(3, (await checkpoints.SingleAsync(_ct)).Sequence);
        Assert.Equal(ids, _calls);
        await db.Entry(claim).ReloadAsync(_ct);
        Assert.NotNull(claim.CompletedAtUtc);
    }

    [Fact]
    public async Task Failed_checkpoint_can_be_retried_without_repeating_the_completed_action()
    {
        await using var root = BuildProvider();
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        var ids = await SeedAsync(db, 3);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_checkpoint BEFORE UPDATE ON Subscriptions
            WHEN NEW.Sequence = 2 BEGIN SELECT RAISE(ABORT, 'checkpoint rejected'); END;
            """, _ct);

        await RunDaemonAsync(root);
        var checkpoints = db.Set<DbSubscription>().AsNoTracking();
        var failed = await checkpoints.SingleAsync(_ct);
        Assert.Equal(SubscriptionState.DeadLettered, failed.State);
        Assert.Equal(1, failed.Sequence);
        Assert.Equal(2, failed.FailedEventSequence);
        Assert.Contains("checkpoint rejected", failed.LastError);
        Assert.Equal(ids[..2], _calls);
        Assert.Equal(2, await db.Set<DbSchedulerEventApplication>().CountAsync(x => x.CompletedAtUtc != null, _ct));

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_checkpoint", _ct);
        await scope.ServiceProvider.GetRequiredService<ISubscriptionManager>()
            .RetryFailedEventAsync(failed.SubscriptionAssemblyQualifiedName, _ct);
        await using var restarted = BuildProvider();
        await RunDaemonAsync(restarted);
        var active = await checkpoints.SingleAsync(_ct);
        Assert.Equal(3, active.Sequence);
        Assert.Equal(SubscriptionState.Active, active.State);
        Assert.Equal(ids, _calls);
    }

    private ServiceProvider BuildProvider(int frequency = 1)
    {
        var path = Path.Join(_directory.FullName, "scheduler.db");
        return new ServiceCollection()
            .AddLogging()
            .AddDbContext<Store>(o => o.UseSqlite($"Data Source={path};Pooling=False;Default Timeout=1"))
            .AddSingleton<IBackgroundJobClient>(new BackgroundJobClient(_jobs))
            .AddEventStore(builder =>
            {
                builder.ExistingDbContext<Store>();
                builder.AddEvent<OrderPlaced>("order_placed");
                builder.AddScheduler(s =>
                {
                    s.UsingHangfire();
                    s.On<OrderPlaced>().Hangfire("timeout", async (e, client, sp, ct) =>
                    {
                        // The action's own connection must already see its durable pending claim.
                        var claim = await sp.GetRequiredService<Store>().Set<DbSchedulerEventApplication>()
                            .SingleAsync(x => x.EventId == e.Id, ct);
                        Assert.Null(claim.CompletedAtUtc);
                        client.Schedule(() => HangfireProbe.Run(e.Id), TimeSpan.FromMinutes(15));
                        _calls.Add(e.Id);
                    });
                });
                builder.AddSubscriptionDaemon<Store>(_ => Substitute.For<IDistributedLockProvider>(), o =>
                {
                    o.MaxRetryAttempts = 1;
                    o.CheckpointFrequency = frequency;
                });
            })
            .BuildServiceProvider();
    }

    private async Task<Guid[]> SeedAsync(Store db, int count)
    {
        await db.Database.EnsureCreatedAsync(_ct);
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await db.Streams.AppendAsync(new AppendOperation(Guid.NewGuid(), ExpectedVersion.NoStream,
            ids.Select(id => new OrderPlaced().WithEventId(id))), _ct);
        return ids;
    }

    private async Task RunDaemonAsync(ServiceProvider root)
    {
        // Wait for the worker to release the subscription lock after its first batch.
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = Substitute.For<IDistributedSynchronizationHandle>();
        handle.DisposeAsync().Returns(_ =>
        {
            released.TrySetResult();
            return ValueTask.CompletedTask;
        });
        var gate = Substitute.For<IDistributedLock>();
        gate.AcquireAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(handle);
        root.GetRequiredService<IDistributedLockProvider>().CreateLock(Arg.Any<string>()).Returns(gate);

        var daemon = root.GetRequiredService<SubscriptionDaemon<Store>>();
        await daemon.StartAsync(_ct);
        try
        {
            await released.Task.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        }
        finally
        {
            await daemon.StopAsync(_ct);
        }
    }

    private sealed class FailingSubscription : IScopedSubscription
    {
        public Task Handle(IEvent @event, CancellationToken ct) => throw new NotSupportedException();

        public async Task HandleAsync(DbContext dbContext, IEvent @event, CancellationToken ct)
        {
            dbContext.Add(new DbProjectionStatus { ProjectionName = "must-rollback" });
            await dbContext.SaveChangesAsync(ct);
            throw new InvalidOperationException("failed after save");
        }
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder) => builder.UseEventStore();
    }
}
