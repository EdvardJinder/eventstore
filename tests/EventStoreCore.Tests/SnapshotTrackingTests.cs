using EventStoreCore.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EventStoreCore.Tests;

public sealed class SnapshotTrackingTests
{
    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll, false)]
    [InlineData(QueryTrackingBehavior.NoTracking, false)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution, false)]
    [InlineData(QueryTrackingBehavior.NoTracking, true)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution, true)]
    public async Task Existing_snapshots_advance_and_upgrade_without_changing_query_defaults(
        QueryTrackingBehavior tracking, bool staged)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var id = Guid.NewGuid();

        ServiceProvider Build(int schema, SnapshotSchemaMismatchBehavior onMismatch = SnapshotSchemaMismatchBehavior.Rebuild)
            => new ServiceCollection()
                .AddDbContext<Store>(options => options.UseSqlite(connection).UseQueryTrackingBehavior(tracking))
                .AddEventStore(builder =>
                {
                    builder.ExistingDbContext<Store>();
                    builder.UseSnapshots(s => s.For<Total>("items", o =>
                    {
                        o.Interval = 2;
                        o.SchemaVersion = schema;
                        o.OnSchemaMismatch = onMismatch;
                    }));
                }).BuildServiceProvider();

        await using var original = Build(1);
        await using var upgraded = Build(2);
        for (var i = 1; i <= 6; i++)
        {
            await using var scope = (i <= 4 ? original : upgraded).CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<Store>();
            if (i == 1) await db.Database.EnsureCreatedAsync(ct);

            if (staged && i > 1)
            {
                var stream = await db.Streams.FetchForWritingAsync("items", id, ct);
                stream!.Append(new Added(i));
                await db.SaveChangesAsync(ct);
            }
            else
            {
                await db.Streams.AppendAsync(new AppendOperation(id, ExpectedVersion.Any, [new Added(i)])
                    { StreamType = "items" }, ct);
            }

            Assert.Equal(tracking, db.ChangeTracker.QueryTrackingBehavior);
            if (i % 2 == 0)
            {
                var row = await db.Set<DbSnapshot>().AsNoTracking().SingleAsync(ct);
                Assert.Equal(i, row.Version);
                Assert.Equal(i <= 4 ? 1 : 2, row.SchemaVersion);
            }
        }

        await using var strict = Build(2, SnapshotSchemaMismatchBehavior.Throw);
        await using var reader = strict.CreateAsyncScope();
        var result = await reader.ServiceProvider.GetRequiredService<Store>()
            .Streams.FetchForReadingAsync<Total>("items", id, ct);
        Assert.NotNull(result);
        Assert.Empty(result.Events);
        Assert.Equal(21, result.State.Sum);
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
            => Sqlite.ModelBuilderExtensions.UseEventStore(builder);
    }

    private sealed record Added(int Value);

    private sealed class Total : IState
    {
        public int Sum { get; set; }
        public void Apply(IEvent @event) => Sum += ((Added)@event.Data).Value;
    }
}
