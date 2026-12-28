using EventStoreCore.Abstractions;
using EventStoreCore.SqlServer;
using Medallion.Threading.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EventStoreCore.Tests;

public sealed class SqlServerSubscriptionTransactionTests(SqlServerFixture server) : IClassFixture<SqlServerFixture>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 2)]
    public async Task Failed_handler_save_is_rolled_back_without_losing_earlier_work(bool mars, long failure)
    {
        var connection = new SqlConnectionStringBuilder(server.ConnectionString)
        {
            MultipleActiveResultSets = mars,
            InitialCatalog = $"batch{Guid.NewGuid():N}"
        }.ConnectionString;
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddDbContext<Store>(o => o.UseSqlServer(connection))
            .AddEventStore(b =>
            {
                b.ExistingDbContext<Store>();
                b.AddEvent<Work>("work");
                b.AddSubscription<Sink>(o => o.Name = "deliver");
                b.AddSubscriptionDaemon<Store>(_ => new SqlDistributedSynchronizationProvider(connection), o =>
                {
                    o.BatchSize = 3;
                    o.CheckpointFrequency = 3;
                    o.RetryDelay = TimeSpan.FromMinutes(5);
                });
            })
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        db.Streams.StartStream(Guid.NewGuid(), events: [new Work(), new Work(), new Work()]);
        await db.SaveChangesAsync(_ct);

        var sink = services.GetRequiredService<Sink>();
        var registration = services.GetRequiredService<SubscriptionRegistration>();
        var daemon = services.GetRequiredService<SubscriptionDaemon<Store>>();
        async Task<int> Poll()
        {
            await using var batch = services.CreateAsyncScope();
            return await daemon.ProcessNextBatchAsync(batch, registration, _ct, CheckpointScopeKey.Global);
        }

        sink.FailAt = failure;
        // With MARS each event requires its own transaction and poll.
        var count = await Poll();
        if (failure == 2) count += await Poll();
        var fault = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(SubscriptionState.Faulted, fault.State);
        Assert.Equal(failure, fault.FailedEventSequence);
        Assert.Equal(failure - 1, fault.Sequence);
        Assert.Equal(fault.Sequence, count);
        Assert.Equal(!mars, sink.Savepoints);
        Assert.Equal(failure - 1, await db.Set<Delivery>().LongCountAsync(_ct));

        sink.FailAt = null;
        await scope.ServiceProvider.GetRequiredService<ISubscriptionManager>().RetryFailedEventAsync("deliver", _ct);
        while (count < 3)
        {
            var processed = await Poll();
            Assert.True(processed > 0);
            count += processed;
        }

        Assert.Equal(0, await Poll());
        var active = await db.Set<DbSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(SubscriptionState.Active, active.State);
        Assert.Equal(3, active.Sequence);
        Assert.Null(active.FailedEventSequence);
        var ids = await db.Set<Delivery>().OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(_ct);
        Assert.Equal([1L, 2L, 3L], ids);
        long[] expected = failure == 1 ? [1, 1, 2, 3] : [1, 2, 2, 3];
        Assert.Equal(expected, sink.Attempts);
    }

    private sealed record Work;
    private sealed class Delivery { public long Id { get; set; } }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.UseEventStore();
            b.Entity<Delivery>().Property(x => x.Id).ValueGeneratedNever();
        }
    }

    private sealed class Sink : IScopedSubscription
    {
        public long? FailAt { get; set; }
        public List<long> Attempts { get; } = [];
        public bool? Savepoints { get; private set; }

        public Task Handle(IEvent @event, CancellationToken ct) => throw new NotSupportedException();

        public async Task HandleAsync(DbContext db, IEvent @event, CancellationToken ct)
        {
            Savepoints = db.Database.CurrentTransaction?.SupportsSavepoints;
            Attempts.Add(@event.Sequence);
            db.Add(new Delivery { Id = @event.Sequence });
            await db.SaveChangesAsync(ct);
            if (@event.Sequence == FailAt) throw new InvalidOperationException("Failure after SQL");
        }
    }
}
