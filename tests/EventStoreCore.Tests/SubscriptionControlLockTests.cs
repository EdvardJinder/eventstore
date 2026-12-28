using EventStoreCore.Abstractions;
using EventStoreCore.Sqlite;
using Medallion.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class SubscriptionControlLockTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private const string Name = "deliver";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_started_while_skip_is_saving_cannot_be_overwritten(bool perTenant)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(_ct);
        using var gate = new SemaphoreSlim(1);
        var tenant = perTenant ? Guid.NewGuid() : Guid.Empty;
        await using var root = Build(connection, gate, perTenant, tenant);
        await using var a = root.CreateAsyncScope();
        await using var b = root.CreateAsyncScope();
        var db = a.ServiceProvider.GetRequiredService<Store>();
        await Seed(db, perTenant, tenant, SubscriptionState.Faulted);
        var first = a.ServiceProvider.GetRequiredService<ISubscriptionManager>();
        var second = b.ServiceProvider.GetRequiredService<ISubscriptionManager>();

        // SQLite executes synchronously until the lock blocks. Without a lock
        // around skip, the replay commits first and is silently overwritten.
        Task? replay = null;
        db.SavingChanges += (_, _) => replay = perTenant
            ? second.ReplayAsync(Name, tenant, ct: _ct)
            : second.ReplayAsync(Name, ct: _ct);
        if (perTenant) await first.SkipFailedEventAsync(Name, tenant, _ct);
        else await first.SkipFailedEventAsync(Name, _ct);

        Assert.NotNull(replay);
        await replay.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        var record = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(0, record.Sequence);
        Assert.Equal(SubscriptionState.Active, record.State);
        Assert.Null(record.FailedEventSequence);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData("pause", SubscriptionState.Active)]
    [InlineData("resume", SubscriptionState.Paused)]
    [InlineData("retry", SubscriptionState.Faulted)]
    [InlineData("skip", SubscriptionState.Faulted)]
    public async Task Mutations_wait_for_the_worker_before_checking_state(string operation, SubscriptionState initial)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(_ct);
        using var gate = new SemaphoreSlim(1);
        var tenant = Guid.NewGuid();
        await using var root = Build(connection, gate, true, tenant);
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await Seed(db, true, tenant, initial);
        var manager = scope.ServiceProvider.GetRequiredService<ISubscriptionManager>();

        // Hold the worker's lock while its transaction changes the checkpoint.
        await gate.WaitAsync(_ct);
        var mutation = operation switch
        {
            "pause" => manager.PauseAsync(Name, tenant, _ct),
            "resume" => manager.ResumeAsync(Name, tenant, _ct),
            "retry" => manager.RetryFailedEventAsync(Name, tenant, _ct),
            _ => manager.SkipFailedEventAsync(Name, tenant, _ct)
        };
        Assert.False(mutation.IsCompleted);
        await using var worker = root.CreateAsyncScope();
        var other = worker.ServiceProvider.GetRequiredService<Store>();
        var state = operation == "pause" ? SubscriptionState.Faulted : SubscriptionState.Active;
        await other.Set<DbSubscription>().ExecuteUpdateAsync(set => set
            .SetProperty(x => x.State, state)
            .SetProperty(x => x.Sequence, 9L), _ct);
        gate.Release();

        await Assert.ThrowsAsync<InvalidOperationException>(() => mutation.WaitAsync(TimeSpan.FromSeconds(5), _ct));
        var record = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(9, record.Sequence);
        Assert.Equal(state, record.State);
        Assert.Equal(1, gate.CurrentCount);
    }

    private async Task Seed(Store db, bool perTenant, Guid tenant, SubscriptionState state)
    {
        await db.Database.EnsureCreatedAsync(_ct);
        db.Add(new DbSubscription
        {
            SubscriptionAssemblyQualifiedName = Name,
            CheckpointScope = perTenant ? CheckpointScope.Tenant : CheckpointScope.Global,
            TenantId = tenant,
            State = state,
            Sequence = 1,
            FailedEventSequence = state == SubscriptionState.Faulted ? 2 : null
        });
        await db.SaveChangesAsync(_ct);
        db.ChangeTracker.Clear();
    }

    private static ServiceProvider Build(SqliteConnection connection, SemaphoreSlim gate, bool perTenant, Guid tenant)
    {
        var provider = Substitute.For<IDistributedLockProvider>();
        var mutex = Substitute.For<IDistributedLock>();
        var expectedName = perTenant ? $"{Name}:tenant:{tenant:N}" : Name;
        provider.CreateLock(Arg.Any<string>()).Returns(call =>
        {
            Assert.Equal(expectedName, call.Arg<string>());
            return mutex;
        });
        mutex.AcquireAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => AcquireAsync(gate, call.Arg<CancellationToken>()));
        return new ServiceCollection().AddLogging()
            .AddDbContext<Store>(o => o.UseSqlite(connection))
            .AddEventStore(b =>
            {
                b.ExistingDbContext<Store>();
                b.AddSubscriptionDaemon<Store>(_ => provider);
                b.AddSubscription<Sink>(o => o.Name = Name);
            }).BuildServiceProvider();
    }

    private static async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        var handle = Substitute.For<IDistributedSynchronizationHandle>();
        handle.DisposeAsync().Returns(_ =>
        {
            gate.Release();
            return ValueTask.CompletedTask;
        });
        return handle;
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder) => builder.UseEventStore();
    }

    private sealed class Sink : ISubscription
    {
        public Task Handle(IEvent @event, CancellationToken ct) => Task.CompletedTask;
    }
}
