using EventStoreCore.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EventStoreCore.Tests;

public sealed class SnapshotSequenceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Snapshots_replay_only_assigned_sequences_even_across_batch_boundaries(
        bool metadata, bool staged)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var services = new ServiceCollection()
            .AddDbContext<Store>(o => o.UseSqlite(connection))
            .AddEventStore(b =>
            {
                b.ExistingDbContext<Store>();
                b.UseSnapshots(s => s
                    .For<History>("orders", o => o.Interval = 2)
                    .For<Count>("orders", o => o.Interval = 2));
            }).BuildServiceProvider();

        var id = Guid.NewGuid();
        for (var batch = 0; batch < 3; batch++)
        {
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<Store>();
                if (batch == 0) await db.Database.EnsureCreatedAsync(ct);
                // Sequence values do not equal stream versions.
                db.Streams.StartStream("other", Guid.NewGuid(), new Added(metadata));
                await db.SaveChangesAsync(ct);
                if (staged)
                {
                    var stream = batch == 0
                        ? db.Streams.StartStream("orders", id, new Added(metadata))
                        : await db.Streams.FetchForWritingAsync("orders", id, ct);
                    if (batch != 0) stream!.Append(new Added(metadata));
                    stream!.Append(new Added(metadata));
                    await db.SaveChangesAsync(ct);
                }
                else
                {
                    await db.Streams.AppendAsync(new AppendOperation(id, ExpectedVersion.Any,
                        [new Added(metadata), new Added(metadata)]) { StreamType = "orders" }, ct);
                }
            }

            await using var read = services.CreateAsyncScope();
            var reader = read.ServiceProvider.GetRequiredService<Store>();
            var full = await reader.Streams.FetchForReadingAsync("orders", id, ct);
            var view = await reader.Streams.FetchForReadingAsync<History>("orders", id, ct);
            var count = await reader.Streams.FetchForReadingAsync<Count>("orders", id, ct);
            Assert.NotNull(full);
            Assert.NotNull(view);
            Assert.NotNull(count);
            Assert.Equal(full.Events.Select(e => e.Sequence), view.State.Sequences);
            Assert.All(view.State.Sequences, value => Assert.True(value > 0));
            Assert.Equal(2, view.Events.Count);
            Assert.Equal(full.Version, count.State.Total);
            Assert.Empty(count.Events);
        }
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
            => Sqlite.ModelBuilderExtensions.UseEventStore(builder);
    }

    private sealed record Added(bool Metadata);

    private sealed class History : IState
    {
        public List<long> Sequences { get; set; } = [];

        public void Apply(IEvent @event) => Sequences.Add(((Added)@event.Data).Metadata
            ? @event.Metadata.GlobalSequence
            : @event.Sequence);
    }

    private sealed class Count : IState
    {
        public int Total { get; set; }
        public void Apply(IEvent @event) => Total++;
    }
}
