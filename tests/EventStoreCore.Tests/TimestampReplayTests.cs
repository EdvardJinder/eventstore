using System.Data.Common;
using EventStoreCore.Abstractions;
using EventStoreCore.Sqlite;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class TimestampReplayTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Replay_never_advances_past_the_first_matching_commit(bool outbox, bool perTenant)
    {
        var beforeMax = new BeforeMax();
        await using var root = Build(beforeMax);
        await using var scope = root.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<Store>();
        await db.Database.OpenConnectionAsync(_ct);
        await db.Database.EnsureCreatedAsync(_ct);
        var tenant = Guid.NewGuid();
        var cutoff = DateTimeOffset.UnixEpoch.AddDays(1);

        async Task Append(Guid tenantId, int minutes)
        {
            await using var writer = root.CreateAsyncScope();
            var other = writer.ServiceProvider.GetRequiredService<Store>();
            var timestamp = cutoff.AddMinutes(minutes);
            if (outbox)
            {
                other.Add(new DbOutboxMessage
                {
                    TenantId = tenantId, EventId = Guid.NewGuid(), Type = typeof(Created).AssemblyQualifiedName!,
                    TypeName = "created", Timestamp = timestamp, Data = "{}"
                });
            }
            else
            {
                other.Streams.StartStream(Guid.NewGuid(), tenantId, events: [new Created()]);
                other.ChangeTracker.Entries<DbEvent>().Single().Entity.Timestamp = timestamp;
            }

            await other.SaveChangesAsync(_ct);
        }

        async Task<long> Replay(DateTimeOffset from)
        {
            if (outbox)
            {
                var manager = services.GetRequiredService<IOutboxSubscriptionManager>();
                if (perTenant) await manager.ReplayAsync("outbox", tenant, fromTimestamp: from, ct: _ct);
                else await manager.ReplayAsync("outbox", fromTimestamp: from, ct: _ct);
                return await db.Set<DbOutboxSubscription>().Select(x => x.Sequence).SingleAsync(_ct);
            }

            var subscriptions = services.GetRequiredService<ISubscriptionManager>();
            if (perTenant) await subscriptions.ReplayAsync("stream", tenant, fromTimestamp: from, ct: _ct);
            else await subscriptions.ReplayAsync("stream", fromTimestamp: from, ct: _ct);
            return await db.Set<DbSubscription>().Select(x => x.Sequence).SingleAsync(_ct);
        }

        Assert.Equal(0, await Replay(cutoff));
        await Append(tenant, -1);
        // A writer commits a matching event just before the head query. A later
        // fallback to MAX would silently acknowledge it without delivery.
        beforeMax.Append = () => Append(tenant, 0);
        Assert.Equal(1, await Replay(cutoff));
        Assert.Null(beforeMax.Append);

        // Sequence 3 belongs to a different tenant. Timestamp order differs from
        // sequence order and the matching row can follow a gap in the tenant log.
        await Append(Guid.NewGuid(), 3);
        await Append(tenant, 2);
        await Append(tenant, 1);
        Assert.Equal(perTenant ? 3 : 2, await Replay(cutoff.AddMinutes(1)));
        Assert.Equal(5, await Replay(cutoff.AddMinutes(4)));
        await Append(Guid.NewGuid(), 4);
        Assert.Equal(perTenant ? 5 : 6, await Replay(cutoff.AddMinutes(5)));
    }

    private static ServiceProvider Build(BeforeMax hook)
    {
        var connection = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var gate = Substitute.For<IDistributedLock>();
        gate.AcquireAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(Substitute.For<IDistributedSynchronizationHandle>()));
        var locks = Substitute.For<IDistributedLockProvider>();
        locks.CreateLock(Arg.Any<string>()).Returns(gate);
        var services = new ServiceCollection().AddLogging().AddSingleton(locks);
        services.AddDbContext<Store>(o => o.UseSqlite(connection).AddInterceptors(hook));
        services.AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddEvent<Created>("created");
            b.AddSubscription<StreamSink>(o => o.Name = "stream");
            b.AddSubscriptionDaemon<Store>();
        });
        return services.AddEntityOutbox<Store>(o => o.AddEvent<Created>("created"))
            .AddOutboxSubscription<OutboxSink>(o => o.Name = "outbox")
            .AddEntityOutboxDaemon<Store>()
            .BuildServiceProvider();
    }

    private sealed class BeforeMax : DbCommandInterceptor
    {
        public Func<Task>? Append { get; set; }
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Append is { } run && command.CommandText.Contains("MAX(", StringComparison.Ordinal))
            {
                Append = null;
                await run();
            }
            return result;
        }
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.UseEventStore();
            builder.UseEntityOutbox();
        }
    }

    private sealed record Created;
    private sealed class OutboxSink : IOutboxSubscription
    {
        public Task Handle(IOutboxEvent @event, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StreamSink : ISubscription
    {
        public Task Handle(IEvent @event, CancellationToken ct) => Task.CompletedTask;
    }
}
