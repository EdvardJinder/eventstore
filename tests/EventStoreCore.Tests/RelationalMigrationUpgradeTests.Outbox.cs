using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using PostgresExtensions = EventStoreCore.Postgres.ModelBuilderExtensions;
using SqlServerExtensions = EventStoreCore.SqlServer.ModelBuilderExtensions;

namespace EventStoreCore.Tests;

public sealed partial class RelationalMigrationUpgradeTests
{
    [Theory]
    [InlineData(MigrationProvider.Postgres, false)]
    [InlineData(MigrationProvider.Postgres, true)]
    [InlineData(MigrationProvider.SqlServer, false)]
    [InlineData(MigrationProvider.SqlServer, true)]
    public async Task Outbox_capture_preserves_long_names_and_checkpoint_after_migration(
        MigrationProvider provider, bool fromBeta)
    {
        var ct = TestContext.Current.CancellationToken;
        var postgres = provider == MigrationProvider.Postgres;
        void Configure(DbContextOptionsBuilder options)
        {
            if (postgres)
                options.UseNpgsql(_postgresFixture.ConnectionString);
            else
                options.UseSqlServer(_sqlServerFixture.ConnectionString);
        }

        // Use varied characters so PostgreSQL compression cannot hide an oversized index entry.
        var random = new Random(110);
        var prefix = new string(Enumerable.Range(0, 4000)
            .Select(_ => (char)random.Next(0x4E00, 0xA000)).ToArray());
        var created = prefix[..451];
        var updated = prefix + "x";
        var deleted = prefix + "y";
        await using var services = new ServiceCollection()
            .AddDbContext<OutboxContext>(Configure)
            .AddEntityOutbox<OutboxContext>(builder =>
            {
                builder.AddEvent<Created>(created);
                builder.AddEvent<Updated>(updated);
                builder.AddEvent<Deleted>(deleted);
                builder.For<Report>().TenantId(report => report.TenantId).On(on => on
                    .Added(change => new Created(change.Entity.Id))
                    .Modified(change => new Updated(change.Entity.Title))
                    .Deleted(change => new Deleted(change.Entity.Id)));
            })
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OutboxContext>();
        var report = new Report();
        await db.Database.EnsureDeletedAsync(ct);
        await db.GetService<IRelationalDatabaseCreator>().CreateAsync(ct);
        IModel? source = null;
        DbOutboxMessage? history = null;
        if (fromBeta)
        {
            var options = new DbContextOptionsBuilder();
            Configure(options);
            (source, history) = await SeedBetaOutboxAsync(options.Options, report.TenantId, prefix[..450], ct);
        }

        var target = db.GetService<IDesignTimeModel>().Model;
        var operations = await ApplyGeneratedMigrationAsync(db, source, target, ct);
        db.Add(report);
        await db.SaveChangesAsync(ct);
        report.Title = "Published";
        db.SaveChanges();
        db.Remove(report);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var rows = db.Set<DbOutboxMessage>().AsNoTracking();
        var reader = scope.ServiceProvider.GetRequiredService<IOutboxReader>();
        long checkpoint = 0;
        if (history is not null)
        {
            Assert.Contains(operations.OfType<DropIndexOperation>(),
                index => index.Name == "IX_OutboxMessages_TypeName_Sequence");
            checkpoint = (await db.Set<DbOutboxSubscription>().SingleAsync(ct)).Sequence;
            Assert.Equal(history.Sequence, checkpoint);
            Assert.Equal(history.TypeName, await rows.Where(m => m.Sequence == checkpoint)
                .Select(m => m.TypeName).SingleAsync(ct));
            var previous = Assert.Single(await reader.ReadAsync(0, 1, report.TenantId, ct));
            Assert.Equal(history.EventId, previous.Id);
            Assert.Equal(checkpoint, previous.Sequence);
            Assert.Equal(new MigrationEvent("before"), previous.Data);
        }

        var messages = await rows.Where(m => m.Sequence > checkpoint)
            .OrderBy(m => m.Sequence).ToArrayAsync(ct);
        Assert.Equal([created, updated, deleted], messages.Select(m => m.TypeName));
        Assert.Equal(messages[1].EventId, await rows.Where(m => m.TypeName == updated)
            .Select(m => m.EventId).SingleAsync(ct));
        var events = await reader.ReadAsync(checkpoint, tenantId: report.TenantId, ct: ct);
        Assert.Equal(messages.Select(m => (m.EventId, m.Sequence)), events.Select(e => (e.Id, e.Sequence)));
        Assert.Collection(events,
            e => Assert.Equal(new Created(report.Id), e.Data),
            e => Assert.Equal(new Updated("Published"), e.Data),
            e => Assert.Equal(new Deleted(report.Id), e.Data));
    }

    private static async Task<(IModel Model, DbOutboxMessage Message)> SeedBetaOutboxAsync(
        DbContextOptions options, Guid tenantId, string name, CancellationToken ct)
    {
        await using var beta = new BetaOutboxContext(options);
        var model = beta.GetService<IDesignTimeModel>().Model;
        await ApplyGeneratedMigrationAsync(beta, null, model, ct);
        var message = CreateOutboxMessage();
        message.TypeName = name;
        message.TenantId = tenantId;
        message.Data = """{"Value":"before"}""";
        beta.Add(message);
        await beta.SaveChangesAsync(ct);
        beta.Add(new DbOutboxSubscription
        {
            SubscriptionAssemblyQualifiedName = "reports",
            Sequence = message.Sequence
        });
        await beta.SaveChangesAsync(ct);
        return (model, message);
    }

    private sealed class Report
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid TenantId { get; set; } = Guid.NewGuid();
        public string Title { get; set; } = "Draft";
    }

    private sealed record Created(Guid Id);
    private sealed record Updated(string Title);
    private sealed record Deleted(Guid Id);

    private sealed class OutboxContext(DbContextOptions<OutboxContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Report>();
            if (Database.IsNpgsql())
                PostgresExtensions.UseEntityOutbox(modelBuilder);
            else
                SqlServerExtensions.UseEntityOutbox(modelBuilder);
        }
    }

    private sealed class BetaOutboxContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Report>();
            ConfigureBetaOutbox(modelBuilder, Database.IsNpgsql());
        }
    }

    private static void ConfigureBetaOutbox(ModelBuilder modelBuilder, bool postgres)
    {
        // Both beta providers used the default (TypeName, Sequence) index.
        ModelBuilderExtensions.ConfigureEntityOutboxModel(modelBuilder);
        var messages = modelBuilder.Entity<DbOutboxMessage>();
        var jsonType = postgres ? "jsonb" : "nvarchar(max)";
        messages.Property(m => m.Data).HasColumnType(jsonType);
        messages.Property(m => m.SourceEntityKey).HasColumnType(jsonType);
    }
}
