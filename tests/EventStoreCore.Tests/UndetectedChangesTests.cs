using EventStoreCore.Abstractions;
using EventStoreCore.Sqlite;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class UndetectedChangesTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("replay", true)]
    [InlineData("replay", false)]
    [InlineData("pause", false)]
    [InlineData("append", false)]
    public async Task Internal_save_preserves_the_edit_until_the_application_saves(string operation, bool detect)
    {
        await using var root = Build();
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.OpenConnectionAsync(_ct);
        await db.Database.EnsureCreatedAsync(_ct);
        var item = new Item { Number = 1 };
        db.Add(item);
        var manager = scope.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();
        await db.SaveChangesAsync(_ct);
        if (operation == "pause") await manager.ReplayAsync("orders", ct: _ct);

        db.ChangeTracker.AutoDetectChangesEnabled = detect;
        item.Number = 2;
        switch (operation)
        {
            case "replay": await manager.ReplayAsync("orders", ct: _ct); break;
            case "pause": await manager.PauseAsync("orders", _ct); break;
            case "append":
                await db.Streams.AppendAsync(new AppendOperation(
                    Guid.NewGuid(), ExpectedVersion.NoStream, [new Updated(7)]), _ct);
                break;
        }

        Assert.Equal(detect, db.ChangeTracker.AutoDetectChangesEnabled);
        Assert.Equal(1, await db.Set<Item>().Select(x => x.Number).SingleAsync(_ct));
        Assert.False(await db.Set<DbOutboxMessage>().AnyAsync(_ct));
        var entry = db.Entry(item);
        Assert.Equal(EntityState.Modified, entry.State);
        Assert.Equal(1, entry.Property(x => x.Number).OriginalValue);
        Assert.Equal(2, item.Number);

        await db.SaveChangesAsync(_ct);
        Assert.Equal(2, await db.Set<Item>().Select(x => x.Number).SingleAsync(_ct));
        Assert.Equal(1, await db.Set<DbOutboxMessage>().CountAsync(_ct));
    }

    [Fact]
    public async Task Replay_rejects_an_undetected_edit_to_its_own_checkpoint()
    {
        await using var root = Build();
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.OpenConnectionAsync(_ct);
        await db.Database.EnsureCreatedAsync(_ct);
        var manager = scope.ServiceProvider.GetRequiredService<IOutboxSubscriptionManager>();
        await manager.ReplayAsync("orders", startSequence: 4, ct: _ct);
        var checkpoint = await db.Set<DbOutboxSubscription>().SingleAsync(_ct);
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        checkpoint.Sequence = 42;

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ReplayAsync("orders", ct: _ct));
        Assert.Equal(42, checkpoint.Sequence);
        Assert.Equal(3, await db.Set<DbOutboxSubscription>().Select(x => x.Sequence).SingleAsync(_ct));
        Assert.False(db.ChangeTracker.AutoDetectChangesEnabled);
    }

    private static ServiceProvider Build()
    {
        var gate = Substitute.For<IDistributedLock>();
        gate.AcquireAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(Substitute.For<IDistributedSynchronizationHandle>()));
        var locks = Substitute.For<IDistributedLockProvider>();
        locks.CreateLock(Arg.Any<string>()).Returns(gate);
        return new ServiceCollection().AddLogging().AddSingleton(locks)
            .AddDbContext<Store>(o => o.UseSqlite("Data Source=:memory:"))
            .AddEntityOutbox<Store>(o =>
            {
                o.AddEvent<Updated>("updated");
                o.For<Item>().On(c => c.Modified(row => new Updated(row.Entity.Number)));
            })
            .AddOutboxSubscription<Sink>(o => o.Name = "orders")
            .AddEntityOutboxDaemon<Store>()
            .BuildServiceProvider();
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<Item>();
            builder.UseEventStore();
            builder.UseEntityOutbox();
        }
    }

    private sealed record Updated(int Number);
    private sealed class Item
    {
        public int Id { get; set; }
        public int Number { get; set; }
    }

    private sealed class Sink : IOutboxSubscription
    {
        public Task Handle(IOutboxEvent @event, CancellationToken ct) => Task.CompletedTask;
    }
}
