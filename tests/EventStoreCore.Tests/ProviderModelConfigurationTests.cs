using EventStoreCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using PostgresExtensions = EventStoreCore.Postgres.ModelBuilderExtensions;
using SqliteExtensions = EventStoreCore.Sqlite.ModelBuilderExtensions;
using SqlServerExtensions = EventStoreCore.SqlServer.ModelBuilderExtensions;

namespace EventStoreCore.Tests;

public class ProviderModelConfigurationTests
{
    private sealed class PostgresContext : DbContext
    {
        public PostgresContext(DbContextOptions<PostgresContext> options) : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            PostgresExtensions.UseEventStore(modelBuilder);
        }
    }

    private sealed class SqlServerContext : DbContext
    {
        public SqlServerContext(DbContextOptions<SqlServerContext> options) : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            SqlServerExtensions.UseEventStore(modelBuilder);
        }
    }

    private sealed class SqliteContext(DbContextOptions<SqliteContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            SqliteExtensions.UseEventStore(modelBuilder);
        }
    }

    private sealed class PostgresOutboxContext(DbContextOptions<PostgresOutboxContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            PostgresExtensions.UseEntityOutbox(modelBuilder);
        }
    }

    private sealed class SqlServerOutboxContext(DbContextOptions<SqlServerOutboxContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            SqlServerExtensions.UseEntityOutbox(modelBuilder);
        }
    }

    private sealed class SqliteOutboxContext(DbContextOptions<SqliteOutboxContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            SqliteExtensions.UseEntityOutbox(modelBuilder);
        }
    }

    [Fact]
    public void PostgresProvider_ConfiguresJsonb()
    {
        var options = new DbContextOptionsBuilder<PostgresContext>()
            .UseNpgsql("Host=localhost;Database=eventstore;Username=postgres;Password=postgres")
            .Options;

        using var context = new PostgresContext(options);
        AssertOriginalSchedulerKey(context);
        AssertOriginalCheckpointKey<DbSubscription>(context);
        AssertOriginalCheckpointKey<DbProjectionStatus>(context);
        var entityType = context.Model.FindEntityType(typeof(DbEvent));
        var property = entityType?.FindProperty(nameof(DbEvent.Data));
        var snapshotEntityType = context.Model.FindEntityType(typeof(DbSnapshot));
        var snapshotProperty = snapshotEntityType?.FindProperty(nameof(DbSnapshot.Data));

        Assert.NotNull(property);
        Assert.Equal("jsonb", property!.GetColumnType());
        Assert.NotNull(snapshotProperty);
        Assert.Equal("jsonb", snapshotProperty!.GetColumnType());
        Assert.Contains(
            "pg_advisory_xact_lock",
            Assert.IsType<string>(context.Model
                .FindAnnotation(SequenceCommitOrder.AcquireLockSqlAnnotation)!
                .Value));
    }

    [Fact]
    public void SqlServerProvider_ConfiguresUnicodeColumn()
    {
        var options = new DbContextOptionsBuilder<SqlServerContext>()
            .UseSqlServer("Server=localhost;Database=eventstore;User Id=sa;Password=Pass@word1;TrustServerCertificate=True;")
            .Options;

        using var context = new SqlServerContext(options);
        var entityType = context.Model.FindEntityType(typeof(DbEvent));
        var property = entityType?.FindProperty(nameof(DbEvent.Data));
        var snapshotEntityType = context.Model.FindEntityType(typeof(DbSnapshot));
        var snapshotProperty = snapshotEntityType?.FindProperty(nameof(DbSnapshot.Data));

        Assert.NotNull(property);
        Assert.Equal("nvarchar(max)", property!.GetColumnType());
        Assert.NotNull(snapshotProperty);
        Assert.Equal("nvarchar(max)", snapshotProperty!.GetColumnType());
        Assert.Contains(
            "sp_getapplock",
            Assert.IsType<string>(context.Model
                .FindAnnotation(SequenceCommitOrder.AcquireLockSqlAnnotation)!
                .Value));
    }

    [Fact]
    public void SqliteProvider_ConfiguresTextColumns()
    {
        var options = new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;

        using var context = new SqliteContext(options);
        AssertOriginalSchedulerKey(context);
        AssertOriginalCheckpointKey<DbSubscription>(context);
        AssertOriginalCheckpointKey<DbProjectionStatus>(context);
        var eventType = context.Model.FindEntityType(typeof(DbEvent));
        var snapshotType = context.Model.FindEntityType(typeof(DbSnapshot));

        Assert.Equal("TEXT", eventType?.FindProperty(nameof(DbEvent.Data))?.GetColumnType());
        Assert.Equal("TEXT", eventType?.FindProperty(nameof(DbEvent.Headers))?.GetColumnType());
        Assert.Equal("TEXT", snapshotType?.FindProperty(nameof(DbSnapshot.Data))?.GetColumnType());
        Assert.Null(context.Model.FindAnnotation(SequenceCommitOrder.AcquireLockSqlAnnotation));
    }

    private static void AssertOriginalCheckpointKey<TEntity>(DbContext context)
    {
        var entity = context.Model.FindEntityType(typeof(TEntity))!;
        Assert.Equal(3, entity.FindPrimaryKey()!.Properties.Count);
        Assert.Null(entity.FindProperty("NameLength"));
    }

    private static void AssertOriginalSchedulerKey(DbContext context)
    {
        var application = context.Model.FindEntityType(typeof(DbSchedulerEventApplication))!;
        Assert.Equal(["ProviderName", "RegistrationName", "TenantId", "EventId"],
            application.FindPrimaryKey()!.Properties.Select(p => p.Name));
        Assert.Null(application.FindProperty(nameof(DbSchedulerEventApplication.ProviderNameLength)));
        Assert.Null(application.FindProperty(nameof(DbSchedulerEventApplication.RegistrationNameLength)));
    }

    [Fact]
    public void PostgresOutboxProvider_ConfiguresJsonb_without_event_store_entities()
    {
        var options = new DbContextOptionsBuilder<PostgresOutboxContext>()
            .UseNpgsql("Host=localhost;Database=eventstore;Username=postgres;Password=postgres")
            .Options;

        using var context = new PostgresOutboxContext(options);
        AssertOriginalCheckpointKey<DbOutboxSubscription>(context);
        var outbox = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(DbOutboxMessage))!;

        Assert.Equal("jsonb", outbox.FindProperty(nameof(DbOutboxMessage.Data))?.GetColumnType());
        Assert.Equal("jsonb", outbox.FindProperty(nameof(DbOutboxMessage.SourceEntityKey))?.GetColumnType());
        Assert.Equal("text", outbox.FindProperty(nameof(DbOutboxMessage.TypeName))?.GetColumnType());
        var nameIndex = Assert.Single(outbox.GetIndexes(), index =>
            index.Properties.Any(p => p.Name == nameof(DbOutboxMessage.TypeName)));
        Assert.Single(nameIndex.Properties);
        Assert.Equal("hash", nameIndex.GetMethod());
        Assert.Null(context.Model.FindEntityType(typeof(DbEvent)));
        Assert.Contains(
            "pg_advisory_xact_lock",
            Assert.IsType<string>(context.Model
                .FindAnnotation(SequenceCommitOrder.AcquireLockSqlAnnotation)!
                .Value));
    }

    [Fact]
    public void SqlServerOutboxProvider_ConfiguresUnicodeColumns_without_event_store_entities()
    {
        var options = new DbContextOptionsBuilder<SqlServerOutboxContext>()
            .UseSqlServer("Server=localhost;Database=eventstore;User Id=sa;Password=Pass@word1;TrustServerCertificate=True;")
            .Options;

        using var context = new SqlServerOutboxContext(options);
        var outbox = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(DbOutboxMessage))!;

        Assert.Equal("nvarchar(max)", outbox.FindProperty(nameof(DbOutboxMessage.Data))?.GetColumnType());
        Assert.Equal("nvarchar(max)", outbox.FindProperty(nameof(DbOutboxMessage.SourceEntityKey))?.GetColumnType());
        Assert.Equal("nvarchar(max)", outbox.FindProperty(nameof(DbOutboxMessage.TypeName))?.GetColumnType());
        Assert.DoesNotContain(outbox.GetIndexes(), index =>
            index.Properties.Any(p => p.Name == nameof(DbOutboxMessage.TypeName)));
        var sequenceIndex = Assert.Single(outbox.GetIndexes(), index =>
            index.Properties.Select(p => p.Name).SequenceEqual([nameof(DbOutboxMessage.Sequence)]));
        Assert.Equal([nameof(DbOutboxMessage.TypeName)], SqlServerIndexExtensions.GetIncludeProperties(sequenceIndex));
        Assert.Null(context.Model.FindEntityType(typeof(DbEvent)));
        Assert.Contains(
            "sp_getapplock",
            Assert.IsType<string>(context.Model
                .FindAnnotation(SequenceCommitOrder.AcquireLockSqlAnnotation)!
                .Value));
    }

    [Fact]
    public void SqliteOutboxProvider_ConfiguresTextColumns_without_event_store_entities()
    {
        var options = new DbContextOptionsBuilder<SqliteOutboxContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;

        using var context = new SqliteOutboxContext(options);
        AssertOriginalCheckpointKey<DbOutboxSubscription>(context);
        var outbox = context.Model.FindEntityType(typeof(DbOutboxMessage));

        Assert.Equal("TEXT", outbox?.FindProperty(nameof(DbOutboxMessage.Data))?.GetColumnType());
        Assert.Equal("TEXT", outbox?.FindProperty(nameof(DbOutboxMessage.SourceEntityKey))?.GetColumnType());
        Assert.Contains(outbox!.GetIndexes(), index => index.Properties.Select(p => p.Name)
            .SequenceEqual([nameof(DbOutboxMessage.TypeName), nameof(DbOutboxMessage.Sequence)]));
        Assert.Null(context.Model.FindEntityType(typeof(DbEvent)));
        Assert.Null(context.Model.FindAnnotation(SequenceCommitOrder.AcquireLockSqlAnnotation));
    }

    [Theory]
    [InlineData("Postgres")]
    [InlineData("SqlServer")]
    [InlineData("Sqlite")]
    public void ProjectionFiltersAreTranslatedBeforeProviderBatchLimits(string provider)
    {
        using DbContext context = provider switch
        {
            "Postgres" => new PostgresContext(new DbContextOptionsBuilder<PostgresContext>()
                .UseNpgsql("Host=localhost;Database=eventstore;Username=postgres;Password=postgres")
                .Options),
            "SqlServer" => new SqlServerContext(new DbContextOptionsBuilder<SqlServerContext>()
                .UseSqlServer("Server=localhost;Database=eventstore;User Id=sa;Password=Pass@word1;TrustServerCertificate=True;")
                .Options),
            "Sqlite" => new SqliteContext(new DbContextOptionsBuilder<SqliteContext>()
                .UseSqlite("Data Source=:memory:")
                .Options),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };

        var options = new ProjectionOptions();
        options.IncludeLogicalEventType("order_created");
        options.IncludeStreamType("orders");
        options.IncludeStream(Guid.NewGuid());
        options.IncludeTenant(Guid.NewGuid());

        var sql = options.ApplyPersistedFilters(context.Set<DbEvent>(), context)
            .OrderBy(@event => @event.Sequence)
            .Take(25)
            .ToQueryString();

        Assert.Contains("WHERE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TypeName", sql, StringComparison.Ordinal);
        Assert.Contains("StreamType", sql, StringComparison.Ordinal);
        Assert.Contains("StreamId", sql, StringComparison.Ordinal);
        Assert.Contains("TenantId", sql, StringComparison.Ordinal);
        Assert.Contains(
            provider == "SqlServer" ? "TOP" : "LIMIT",
            sql,
            StringComparison.OrdinalIgnoreCase);
    }
}
