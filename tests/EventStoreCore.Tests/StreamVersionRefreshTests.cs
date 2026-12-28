using EventStoreCore.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EventStoreCore.Tests;

public sealed class StreamVersionRefreshTests(PostgresFixture postgres, SqlServerFixture sqlServer)
    : IClassFixture<PostgresFixture>, IClassFixture<SqlServerFixture>
{
    [Theory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task Reused_context_sees_new_versions_for_writing_and_appending(string provider)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var builder = new DbContextOptionsBuilder<Store>();
        if (provider == "sqlite")
        {
            await connection.OpenAsync(ct);
            builder.UseSqlite(connection);
        }
        else if (provider == "postgres") builder.UseNpgsql(postgres.ConnectionString);
        else builder.UseSqlServer(sqlServer.ConnectionString);
        await using var first = new Store(builder.Options);
        await using var other = new Store(builder.Options);
        await first.Database.EnsureCreatedAsync(ct);

        var id = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        AppendOperation Next(long version) => new(id, ExpectedVersion.Exact(version), [new Credit(1)])
        {
            StreamType = "account", TenantId = tenant
        };
        first.Streams.StartStream("account", id, tenant, new Credit(1));
        await first.SaveChangesAsync(ct);
        await other.Streams.AppendAsync(Next(1), ct);

        var write = await first.Streams.FetchForWritingAsync("account", id, tenant, ct);
        Assert.Equal(2, write!.Version);
        Assert.Equal([1L, 2L], write.Events.Select(e => e.Version));
        Assert.False(first.ChangeTracker.HasChanges());

        await other.Streams.AppendAsync(Next(2), ct);
        var typed = await first.Streams.FetchForWritingAsync<Balance>("account", id, tenant, ct);
        Assert.Equal(3, typed!.Version);
        Assert.Equal(3, typed.State.Value);
        Assert.False(first.ChangeTracker.HasChanges());

        await other.Streams.AppendAsync(Next(3), ct);
        var conflict = await Assert.ThrowsAsync<EventStoreConcurrencyException>(() =>
            first.Streams.AppendAsync(Next(3), ct));
        Assert.Equal(4, conflict.ActualVersion);
        Assert.False(first.ChangeTracker.HasChanges());

        await other.Streams.AppendAsync(Next(4), ct);
        var result = await first.Streams.AppendAsync(Next(5), ct);
        Assert.Equal(6, result.CurrentVersion);
        Assert.Equal(6, Assert.Single(result.Events).StreamVersion);

        var pending = await first.Streams.FetchForWritingAsync("account", id, tenant, ct);
        pending!.Append(new Credit(2));
        var again = await first.Streams.FetchForWritingAsync<Balance>("account", id, tenant, ct);
        Assert.Equal(7, again!.Version);
        Assert.Equal(8, again.State.Value);
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.Streams.AppendAsync(Next(6), ct));
        await first.SaveChangesAsync(ct);
        Assert.Equal(8, (await other.Streams.FetchForReadingAsync<Balance>("account", id, tenant, ct))!.State.Value);
    }

    private sealed record Credit(int Value);

    private sealed class Balance : IState
    {
        public int Value { get; set; }
        public void Apply(IEvent e) => Value += ((Credit)e.Data).Value;
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            if (Database.IsSqlite()) Sqlite.ModelBuilderExtensions.UseEventStore(builder);
            else if (Database.IsNpgsql()) Postgres.ModelBuilderExtensions.UseEventStore(builder);
            else SqlServer.ModelBuilderExtensions.UseEventStore(builder);
        }
    }
}
