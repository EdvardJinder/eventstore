using EventStoreCore.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EventStoreCore.Tests;

public sealed class EventTypeRegistrationOrderTests(PostgresFixture postgres, SqlServerFixture sqlServer)
    : IClassFixture<PostgresFixture>, IClassFixture<SqlServerFixture>
{
    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    [InlineData("postgres", false)]
    [InlineData("postgres", true)]
    [InlineData("sqlserver", false)]
    [InlineData("sqlserver", true)]
    [InlineData("sqlite", false, true)]
    [InlineData("sqlite", true, true)]
    public async Task Stored_events_use_the_stream_schema_in_either_registration_order(
        string provider, bool outboxFirst, bool sharedType = false)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        if (provider == "sqlite") await connection.OpenAsync(ct);
        void Configure(DbContextOptionsBuilder options)
        {
            switch (provider)
            {
                case "sqlite": options.UseSqlite(connection); break;
                case "postgres": options.UseNpgsql(postgres.ConnectionString); break;
                case "sqlserver": options.UseSqlServer(sqlServer.ConnectionString); break;
                default: throw new ArgumentOutOfRangeException(nameof(provider));
            }
        }

        var streamId = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        // Write the original contract before the application knows about version 2.
        await using (var writer = new ServiceCollection()
            .AddDbContext<Store>(Configure)
            .AddEventStore(b =>
            {
                b.ExistingDbContext<Store>();
                b.AddEvent<OldWork>(sharedType ? "previous_work" : "work");
            })
            .BuildServiceProvider())
        {
            await using var writeScope = writer.CreateAsyncScope();
            var db = writeScope.ServiceProvider.GetRequiredService<Store>();
            await db.Database.EnsureCreatedAsync(ct);
            await db.Streams.AppendAsync(new AppendOperation(streamId, ExpectedVersion.NoStream,
                [new OldWork("first").WithEventId(eventId)]) { TenantId = tenant }, ct);
        }

        var services = new ServiceCollection().AddDbContext<Store>(Configure);
        void AddOutbox() => services.AddEntityOutbox<Store>(outbox =>
        {
            outbox.AddEvent<Invoice>("invoice");
            if (sharedType)
                outbox.AddEvent<Work>("work", e => e.AddAlias("previous_work"));
        });

        if (outboxFirst) AddOutbox();
        services.AddEventStore(builder =>
        {
            builder.ExistingDbContext<Store>();
            builder.AddEvent<Work>("work", 2, e => e.AddUpcaster(1, 2,
                json => json.Replace("\"Title\"", "\"Name\"", StringComparison.Ordinal)));
        });
        if (!outboxFirst) AddOutbox();

        await using var reader = services.BuildServiceProvider();
        Assert.Single(reader.GetServices<EventTypeRegistry>());
        await using var scope = reader.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<Store>();
        var stream = await store.Streams.FetchForReadingAsync(streamId, tenant, ct);
        var fromStream = Assert.Single(stream!.Events);
        Assert.Equal(eventId, fromStream.Id);
        Assert.Equal(new Work("first"), fromStream.Data);

        var page = await store.EventLog.ReadPageAsync(new EventLogReadOptions { TenantId = tenant }, ct);
        var fromLog = Assert.Single(page.Events);
        Assert.Equal(eventId, fromLog.Id);
        Assert.Equal(new Work("first"), fromLog.Data);

        await store.Streams.AppendAsync(new AppendOperation(streamId, ExpectedVersion.Exact(1),
            [new Work("second")]) { TenantId = tenant }, ct);
        var rows = await store.Events.AsNoTracking().Where(e => e.StreamId == streamId)
            .OrderBy(e => e.Version).ToArrayAsync(ct);
        Assert.Equal([1, 2], rows.Select(e => e.SchemaVersion));
        Assert.Contains("Title", rows[0].Data);
        Assert.Equal("work", rows[1].TypeName);

        var historical = await store.Streams.FetchForReadingAsync(streamId, tenant, 1L, ct);
        Assert.Equal(1, historical!.Version);
        var first = Assert.Single(historical.Events);
        Assert.Equal(eventId, first.Id);
        Assert.Equal(new Work("first"), first.Data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Outbox_payloads_use_named_converters_without_reapplying_stream_schema_steps(bool outboxFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var services = new ServiceCollection().AddDbContext<Store>(o => o.UseSqlite(connection));
        void AddOutbox() => services.AddEntityOutbox<Store>(outbox =>
        {
            outbox.AddEvent<Work>("work", e => e
                .AddAlias("work_alias")
                .AddUpcaster<OldWork>("old_work", old => new Work(old.Title)));
            outbox.For<Invoice>().On(change => change.Added(entry => new Work(entry.Entity.Name)));
        });

        if (outboxFirst) AddOutbox();
        services.AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddEvent<Work>("work", 2, e => e.AddUpcaster(1, 2,
                _ => throw new InvalidOperationException("Expected a versioned stream event.")));
        });
        if (!outboxFirst) AddOutbox();

        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Store>();
            await db.Database.EnsureCreatedAsync(ct);
            db.Add(new Invoice { Name = "current" });
            db.Add(new DbOutboxMessage
            {
                EventId = Guid.NewGuid(), Type = "Removed.Type", TypeName = "old_work",
                Data = """{"Title":"legacy"}"""
            });
            db.Add(new DbOutboxMessage
            {
                EventId = Guid.NewGuid(), Type = "Removed.Type", TypeName = "work_alias",
                Data = """{"Name":"alias"}"""
            });
            await db.SaveChangesAsync(ct);
        }

        await using var readScope = provider.CreateAsyncScope();
        var reader = readScope.ServiceProvider.GetRequiredService<IOutboxReader>();
        var messages = await reader.ReadAsync(0, ct: ct);
        Assert.Equal(["alias", "current", "legacy"],
            messages.Select(m => Assert.IsType<Work>(m.Data).Name).Order());
    }

    private sealed record OldWork(string Title);
    private sealed record Work(string Name);
    private sealed class Invoice
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<Invoice>();
            if (Database.IsSqlite())
            {
                Sqlite.ModelBuilderExtensions.UseEventStore(builder);
                Sqlite.ModelBuilderExtensions.UseEntityOutbox(builder);
            }
            else if (Database.IsNpgsql())
            {
                Postgres.ModelBuilderExtensions.UseEventStore(builder);
                Postgres.ModelBuilderExtensions.UseEntityOutbox(builder);
            }
            else
            {
                SqlServer.ModelBuilderExtensions.UseEventStore(builder);
                SqlServer.ModelBuilderExtensions.UseEntityOutbox(builder);
            }
        }
    }
}
