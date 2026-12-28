using EventStoreCore;
using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using PostgresExtensions = EventStoreCore.Postgres.ModelBuilderExtensions;
using SqliteExtensions = EventStoreCore.Sqlite.ModelBuilderExtensions;
using SqlServerExtensions = EventStoreCore.SqlServer.ModelBuilderExtensions;

namespace EventStoreCore.Tests;

public sealed partial class RelationalMigrationUpgradeTests :
    IClassFixture<PostgresFixture>,
    IClassFixture<SqlServerFixture>
{
    private const int StreamCount = 24;
    private const int EventsPerStream = 8;
    private const int OutboxMessageCount = 32;

    private readonly PostgresFixture _postgresFixture;
    private readonly SqlServerFixture _sqlServerFixture;

    public RelationalMigrationUpgradeTests(
        PostgresFixture postgresFixture,
        SqlServerFixture sqlServerFixture)
    {
        _postgresFixture = postgresFixture;
        _sqlServerFixture = sqlServerFixture;
    }

    public static IEnumerable<object[]> ExistingProviders =>
    [
        [MigrationProvider.Postgres],
        [MigrationProvider.SqlServer]
    ];

    [Theory]
    [MemberData(nameof(ExistingProviders))]
    public async Task Generated_migration_upgrades_populated_previous_schema(
        MigrationProvider provider)
    {
        await VerifyUpgradeAsync(
            provider switch
            {
                MigrationProvider.Postgres =>
                    options => options.UseNpgsql(_postgresFixture.ConnectionString),
                MigrationProvider.SqlServer =>
                    options => options.UseSqlServer(_sqlServerFixture.ConnectionString),
                _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
            },
            provider switch
            {
                MigrationProvider.Postgres =>
                    options => new PreviousPostgresContext(options),
                MigrationProvider.SqlServer =>
                    options => new PreviousSqlServerContext(options),
                _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
            },
            provider switch
            {
                MigrationProvider.Postgres =>
                    options => new CurrentPostgresContext(options),
                MigrationProvider.SqlServer =>
                    options => new CurrentSqlServerContext(options),
                _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
            });
    }

    [Theory]
    [MemberData(nameof(ExistingProviders))]
    public async Task Upgrade_from_101_preserves_long_event_names_and_pages_by_the_full_name(
        MigrationProvider provider)
    {
        var ct = TestContext.Current.CancellationToken;
        var postgres = provider == MigrationProvider.Postgres;
        var (boundaryName, name, otherName) = LongEventNames(provider);
        await using var services = new ServiceCollection()
            .AddEventStore(builder =>
            {
                builder.AddEvent<BoundaryEvent>(boundaryName);
                builder.AddEvent<MigrationEvent>(name);
                builder.AddEvent<LongEvent>(otherName);
            })
            .BuildServiceProvider();
        var optionsBuilder = new DbContextOptionsBuilder().UseApplicationServiceProvider(services);
        var options = postgres
            ? optionsBuilder.UseNpgsql(_postgresFixture.ConnectionString).Options
            : optionsBuilder.UseSqlServer(_sqlServerFixture.ConnectionString).Options;
        var streamId = Guid.NewGuid();
        IModel legacyModel;
        DbEvent[] history;
        await using (var legacy = new EventStore101Context(options))
        {
            await legacy.Database.EnsureDeletedAsync(ct);
            await legacy.Database.EnsureCreatedAsync(ct);
            legacyModel = legacy.GetService<IDesignTimeModel>().Model;
            legacy.Streams.StartStream(streamId, events:
                [new BoundaryEvent(), new MigrationEvent("before"), new LongEvent()]);
            await legacy.SaveChangesAsync(ct);
            history = await legacy.Events.AsNoTracking().OrderBy(e => e.Version).ToArrayAsync(ct);
            Assert.Equal([boundaryName, name, otherName], history.Select(e => e.TypeName));
        }

        await using MigrationContractContext current = postgres
            ? new CurrentPostgresContext(options)
            : new CurrentSqlServerContext(options);
        var currentModel = current.GetService<IDesignTimeModel>().Model;
        var operations = await ApplyGeneratedMigrationAsync(current, legacyModel, currentModel, ct);
        Assert.DoesNotContain(operations.OfType<AlterColumnOperation>(),
            column => column.Table == "Events" && column.Name == nameof(DbEvent.TypeName));
        AssertEventNameIndex(currentModel, provider);

        var stream = await current.Streams.FetchForReadingAsync(streamId, ct);
        Assert.NotNull(stream);
        Assert.Equal(history.Select(e => (e.EventId, e.Sequence, e.Version, e.TypeName)),
            stream.Events.Select(e => (e.Id, e.Sequence, e.Version, e.TypeName)));

        await current.Streams.AppendAsync(streamId, ExpectedVersion.Exact(3),
            [new MigrationEvent("after"), new LongEvent()], ct);
        var first = await current.EventLog.ReadPageAsync(
            new EventLogReadOptions { EventTypes = [name], MaxCount = 1 }, ct);
        var before = Assert.Single(first.Events);
        Assert.Equal(name, before.TypeName);
        Assert.Equal("before", Assert.IsType<MigrationEvent>(before.Data).Value);
        Assert.True(first.HasMore);
        var last = await current.EventLog.ReadPageAsync(new EventLogReadOptions
        {
            EventTypes = [name],
            AfterSequence = first.NextSequence!.Value,
            ThroughSequence = first.HeadSequence,
            MaxCount = 1
        }, ct);
        var after = Assert.Single(last.Events);
        Assert.Equal(name, after.TypeName);
        Assert.Equal("after", Assert.IsType<MigrationEvent>(after.Data).Value);
        Assert.False(last.HasMore);
        var others = await current.EventLog.ReadPageAsync(new EventLogReadOptions { EventTypes = [otherName] }, ct);
        Assert.Equal([3L, 5L], others.Events.Select(e => e.Version));
        Assert.All(others.Events, e => Assert.Equal(otherName, e.TypeName));
    }

    private static (string Boundary, string Name, string OtherName) LongEventNames(MigrationProvider provider)
    {
        if (provider == MigrationProvider.SqlServer)
        {
            var prefix = new string('å', 450);
            return (prefix, prefix + "x", prefix + new string('y', 3551));
        }

        // A repeated character compresses enough to hide PostgreSQL's B-tree entry limit.
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var ascii = new string(new Random(110).GetItems(alphabet.ToCharArray(), 4000));
        return (ascii[..2700], ascii + "x", ascii + "y");
    }

    private static void AssertEventNameIndex(IModel model, MigrationProvider provider)
    {
        var indexes = model.FindEntityType(typeof(DbEvent))!.GetIndexes().ToArray();
        if (provider == MigrationProvider.Postgres)
        {
            var nameIndex = Assert.Single(indexes, index =>
                index.Properties.Any(p => p.Name == nameof(DbEvent.TypeName)));
            Assert.Equal(nameof(DbEvent.TypeName), Assert.Single(nameIndex.Properties).Name);
            Assert.Equal("hash", nameIndex.GetMethod());
            return;
        }

        Assert.DoesNotContain(indexes, index => index.Properties.Any(p => p.Name == nameof(DbEvent.TypeName)));
        var sequenceIndex = Assert.Single(indexes, index =>
            index.Properties.Select(p => p.Name).SequenceEqual([nameof(DbEvent.Sequence)]));
        Assert.Equal([nameof(DbEvent.TypeName)], SqlServerIndexExtensions.GetIncludeProperties(sequenceIndex));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Postgres_accepts_long_multibyte_names_after_migration(bool fromBeta)
    {
        var ct = TestContext.Current.CancellationToken;
        // Each CJK character takes three bytes in UTF-8.
        var random = new Random(110);
        var name = new string(Enumerable.Range(0, 1600)
            .Select(_ => (char)random.Next(0x4E00, 0xA000)).ToArray());
        await using var services = new ServiceCollection()
            .AddEventStore(builder => builder.AddEvent<LongEvent>(name))
            .BuildServiceProvider();
        var options = new DbContextOptionsBuilder()
            .UseNpgsql(_postgresFixture.ConnectionString)
            .UseApplicationServiceProvider(services)
            .Options;
        await using var current = new CurrentPostgresContext(options);
        await current.Database.EnsureDeletedAsync(ct);
        await current.GetService<IRelationalDatabaseCreator>().CreateAsync(ct);
        IModel? source = null;
        if (fromBeta)
        {
            await using var beta = new BetaPostgresContext(options);
            source = beta.GetService<IDesignTimeModel>().Model;
            await ApplyGeneratedMigrationAsync(beta, null, source, ct);
            beta.Streams.StartStream(Guid.NewGuid(), events: [new MigrationEvent("before")]);
            await beta.SaveChangesAsync(ct);
        }

        var target = current.GetService<IDesignTimeModel>().Model;
        var operations = await ApplyGeneratedMigrationAsync(current, source, target, ct);
        current.Streams.StartStream(Guid.NewGuid(), events: [new LongEvent()]);
        await current.SaveChangesAsync(ct);
        var page = await current.EventLog.ReadPageAsync(new EventLogReadOptions { EventTypes = [name] }, ct);
        Assert.Equal(name, Assert.Single(page.Events).TypeName);
        Assert.Contains(operations.OfType<CreateIndexOperation>(),
            index => index.Table == "Events" && index.Name == "IX_Events_TypeName");
        if (fromBeta)
        {
            Assert.Contains(operations.OfType<DropIndexOperation>(),
                index => index.Table == "Events" && index.Name == "IX_Events_TypeName_Sequence");
            var all = await current.EventLog.ReadPageAsync(new EventLogReadOptions(), ct);
            Assert.Collection(all.Events,
                first => Assert.Equal("before", Assert.IsType<MigrationEvent>(first.Data).Value),
                second => Assert.Equal(name, second.TypeName));
        }
    }

    [Fact]
    public async Task SqlServer_upgrade_from_beta_widens_indexed_event_names_and_preserves_history()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = new string('x', 451);
        await using var services = new ServiceCollection()
            .AddEventStore(builder => builder.AddEvent<LongEvent>(name))
            .BuildServiceProvider();
        var options = new DbContextOptionsBuilder()
            .UseSqlServer(_sqlServerFixture.ConnectionString)
            .UseApplicationServiceProvider(services)
            .Options;
        var streamId = Guid.NewGuid();
        IModel betaModel;
        await using (var beta = new BetaSqlServerContext(options))
        {
            await beta.Database.EnsureDeletedAsync(ct);
            await beta.Database.EnsureCreatedAsync(ct);
            betaModel = beta.GetService<IDesignTimeModel>().Model;
            beta.Streams.StartStream(streamId, events: [new MigrationEvent("before")]);
            await beta.SaveChangesAsync(ct);
        }

        await using var current = new CurrentSqlServerContext(options);
        var currentModel = current.GetService<IDesignTimeModel>().Model;
        var operations = await ApplyGeneratedMigrationAsync(current, betaModel, currentModel, ct);
        var change = Assert.Single(operations.OfType<AlterColumnOperation>(),
            column => column.Table == "Events" && column.Name == nameof(DbEvent.TypeName));
        Assert.Equal("nvarchar(450)", change.OldColumn.ColumnType);
        Assert.Equal("nvarchar(max)", change.ColumnType);

        await current.Streams.AppendAsync(streamId, ExpectedVersion.Exact(1), [new LongEvent()], ct);
        var stream = await current.Streams.FetchForReadingAsync(streamId, ct);
        Assert.NotNull(stream);
        Assert.Collection(stream.Events,
            first => Assert.Equal("before", Assert.IsType<MigrationEvent>(first.Data).Value),
            second => Assert.Equal(name, second.TypeName));
    }

    [Fact]
    public async Task Generated_initial_migration_creates_working_sqlite_schema()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"eventstore-migration-{Guid.NewGuid():N}.db");
        try
        {
            var optionsBuilder = new DbContextOptionsBuilder();
            optionsBuilder.UseSqlite(
                $"Data Source={databasePath};Pooling=False");
            var cancellationToken = TestContext.Current.CancellationToken;

            await using var current = new CurrentSqliteContext(optionsBuilder.Options);
            var databaseCreator = current.GetService<IRelationalDatabaseCreator>();
            await databaseCreator.CreateAsync(cancellationToken);
            var currentModel = current.GetService<IDesignTimeModel>().Model;
            await ApplyGeneratedMigrationAsync(
                current,
                sourceModel: null,
                currentModel,
                cancellationToken);

            await current.Database.OpenConnectionAsync(cancellationToken);
            await using (var command = current.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText =
                    "SELECT pk FROM pragma_table_info('Events') WHERE name = 'Sequence'";
                Assert.Equal(
                    1L,
                    Convert.ToInt64(
                        await command.ExecuteScalarAsync(cancellationToken)));
            }
            await current.Database.CloseConnectionAsync();

            SeedData(current);
            await current.SaveChangesAsync(cancellationToken);
            var eventHead = await current.Set<DbEvent>()
                .MaxAsync(@event => @event.Sequence, cancellationToken);
            var outboxHead = await current.Set<DbOutboxMessage>()
                .MaxAsync(message => message.Sequence, cancellationToken);
            current.ChangeTracker.Clear();

            await VerifyPopulatedSchemaAsync(
                current,
                eventHead,
                outboxHead,
                cancellationToken);
        }
        finally
        {
            File.Delete(databasePath);
        }
    }

    private static async Task VerifyUpgradeAsync(
        Action<DbContextOptionsBuilder> configureProvider,
        Func<DbContextOptions, MigrationContractContext> createPreviousContext,
        Func<DbContextOptions, MigrationContractContext> createCurrentContext)
    {
        var optionsBuilder = new DbContextOptionsBuilder();
        configureProvider(optionsBuilder);
        var cancellationToken = TestContext.Current.CancellationToken;

        IModel previousModel;
        long previousEventHead;
        long previousOutboxHead;
        await using (var previous = createPreviousContext(optionsBuilder.Options))
        {
            var databaseCreator = previous.GetService<IRelationalDatabaseCreator>();
            if (await databaseCreator.ExistsAsync(cancellationToken))
            {
                await databaseCreator.DeleteAsync(cancellationToken);
            }

            await databaseCreator.CreateAsync(cancellationToken);
            previousModel = previous.GetService<IDesignTimeModel>().Model;
            await ApplyGeneratedMigrationAsync(
                previous,
                sourceModel: null,
                previousModel,
                cancellationToken);

            SeedData(previous);
            await previous.SaveChangesAsync(cancellationToken);

            previousEventHead = await previous.Set<DbEvent>()
                .MaxAsync(@event => @event.Sequence, cancellationToken);
            previousOutboxHead = await previous.Set<DbOutboxMessage>()
                .MaxAsync(message => message.Sequence, cancellationToken);
        }

        await using var current = createCurrentContext(optionsBuilder.Options);
        var currentModel = current.GetService<IDesignTimeModel>().Model;
        var operations = await ApplyGeneratedMigrationAsync(
            current,
            previousModel,
            currentModel,
            cancellationToken);

        AssertUpgradeOperations(operations);
        await VerifyPopulatedSchemaAsync(
            current,
            previousEventHead,
            previousOutboxHead,
            cancellationToken);
    }

    private static async Task VerifyPopulatedSchemaAsync(
        MigrationContractContext current,
        long previousEventHead,
        long previousOutboxHead,
        CancellationToken cancellationToken)
    {
        Assert.Equal(
            StreamCount,
            await current.Set<DbStream>().CountAsync(cancellationToken));
        Assert.Equal(
            StreamCount * EventsPerStream,
            await current.Set<DbEvent>().CountAsync(cancellationToken));
        Assert.Equal(
            OutboxMessageCount,
            await current.Set<DbOutboxMessage>().CountAsync(cancellationToken));
        Assert.Equal(
            StreamCount * EventsPerStream,
            await current.Set<DbEvent>()
                .Select(@event => @event.Sequence)
                .Distinct()
                .CountAsync(cancellationToken));

        current.Streams.StartStream(
            "migration-verification",
            Guid.NewGuid(),
            events: [new MigrationEvent("after-upgrade")]);
        var newOutboxMessage = CreateOutboxMessage();
        current.Set<DbOutboxMessage>().Add(newOutboxMessage);
        await current.SaveChangesAsync(cancellationToken);

        var newEventSequence = await current.Set<DbEvent>()
            .MaxAsync(@event => @event.Sequence, cancellationToken);
        Assert.True(newEventSequence > previousEventHead);
        Assert.True(newOutboxMessage.Sequence > previousOutboxHead);

        var existingEvent = await current.Set<DbEvent>()
            .AsNoTracking()
            .OrderBy(@event => @event.Sequence)
            .FirstAsync(cancellationToken);
        current.Set<DbEvent>().Add(
            new DbEvent
            {
                EventId = Guid.NewGuid(),
                StreamId = existingEvent.StreamId,
                StreamType = existingEvent.StreamType,
                TenantId = existingEvent.TenantId,
                Version = existingEvent.Version,
                Type = existingEvent.Type,
                TypeName = existingEvent.TypeName,
                Data = existingEvent.Data,
                Timestamp = DateTimeOffset.UtcNow,
                Headers = "{}",
                SchemaVersion = 1
            });
        await Assert.ThrowsAsync<DbUpdateException>(
            () => current.SaveChangesAsync(cancellationToken));
    }

    private static async Task<IReadOnlyList<MigrationOperation>> ApplyGeneratedMigrationAsync(
        DbContext context,
        IModel? sourceModel,
        IModel targetModel,
        CancellationToken cancellationToken)
    {
        var modelDiffer = context.GetService<IMigrationsModelDiffer>();
        var operations = modelDiffer.GetDifferences(
            sourceModel?.GetRelationalModel(),
            targetModel.GetRelationalModel());
        var commands = context.GetService<IMigrationsSqlGenerator>()
            .Generate(operations, targetModel);
        await context.GetService<IMigrationCommandExecutor>()
            .ExecuteNonQueryAsync(
                commands,
                context.GetService<IRelationalConnection>(),
                cancellationToken);
        return operations;
    }

    private static void AssertUpgradeOperations(
        IReadOnlyList<MigrationOperation> operations)
    {
        Assert.Contains(
            operations.OfType<DropPrimaryKeyOperation>(),
            operation => operation.Table == "Events");
        Assert.Contains(
            operations.OfType<DropIndexOperation>(),
            operation =>
                operation.Table == "Events" &&
                operation.Name == "IX_Events_Sequence");
        Assert.Contains(
            operations.OfType<AddPrimaryKeyOperation>(),
            operation =>
                operation.Table == "Events" &&
                operation.Columns.SequenceEqual([nameof(DbEvent.Sequence)]));
        Assert.Contains(
            operations.OfType<CreateIndexOperation>(),
            operation =>
                operation.Table == "Events" &&
                operation.IsUnique &&
                operation.Columns.SequenceEqual(
                [
                    nameof(DbEvent.StreamId),
                    nameof(DbEvent.StreamType),
                    nameof(DbEvent.TenantId),
                    nameof(DbEvent.Version)
                ]));
    }

    private static void SeedData(MigrationContractContext context)
    {
        for (var streamIndex = 0; streamIndex < StreamCount; streamIndex++)
        {
            var events = Enumerable.Range(0, EventsPerStream)
                .Select(eventIndex => (object)new MigrationEvent(
                    $"{streamIndex}:{eventIndex}"))
                .ToArray();
            context.Streams.StartStream(
                $"migration-{streamIndex % 3}",
                Guid.NewGuid(),
                new Guid(streamIndex % 4, 0, 0, new byte[8]),
                events);
        }

        context.Set<DbOutboxMessage>().AddRange(
            Enumerable.Range(0, OutboxMessageCount)
                .Select(_ => CreateOutboxMessage()));
    }

    private static DbOutboxMessage CreateOutboxMessage() =>
        new()
        {
            EventId = Guid.NewGuid(),
            Type = typeof(MigrationEvent).AssemblyQualifiedName!,
            TypeName = nameof(MigrationEvent),
            Data = "{}",
            Timestamp = DateTimeOffset.UtcNow,
            SourceEntityType = typeof(object).AssemblyQualifiedName!,
            SourceEntityKey = "{}"
        };

    public enum MigrationProvider
    {
        Postgres,
        SqlServer
    }

    private sealed record MigrationEvent(string Value);
    private sealed record BoundaryEvent;
    private sealed record LongEvent;

    // Keep the 1.0.1 stream/event schema independent of the current provider's indexes.
    private sealed class EventStore101Context(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var streams = modelBuilder.Entity<DbStream>().ToTable("Streams");
            streams.HasKey(s => new { s.Id, s.StreamType, s.TenantId });
            streams.HasMany(s => s.Events).WithOne()
                .HasForeignKey(e => new { e.StreamId, e.StreamType, e.TenantId });

            var events = modelBuilder.Entity<DbEvent>().ToTable("Events");
            events.HasKey(e => new { e.StreamId, e.StreamType, e.TenantId, e.Version });
            events.HasAlternateKey(e => e.EventId);
            events.Property(e => e.Sequence).ValueGeneratedOnAdd();
            events.Property(e => e.TypeName).HasColumnType(Database.IsNpgsql() ? "text" : "nvarchar(max)")
                .HasDefaultValue(string.Empty);
            if (Database.IsNpgsql())
                events.Property(e => e.Data).HasColumnType("jsonb");
            events.HasIndex(e => new { e.TenantId, e.StreamType, e.Type });
            events.Ignore(e => e.Actor);
            events.Ignore(e => e.CausationId);
            events.Ignore(e => e.CorrelationId);
            events.Ignore(e => e.Headers);
            events.Ignore(e => e.SchemaVersion);
        }
    }

    private abstract class MigrationContractContext(DbContextOptions options)
        : DbContext(options)
    {
        protected static void ConfigurePreviousEventKey(ModelBuilder modelBuilder)
        {
            var eventBuilder = modelBuilder.Entity<DbEvent>();
            var entityType = eventBuilder.Metadata;
            var compositeProperties = new[]
            {
                entityType.FindProperty(nameof(DbEvent.StreamId))!,
                entityType.FindProperty(nameof(DbEvent.StreamType))!,
                entityType.FindProperty(nameof(DbEvent.TenantId))!,
                entityType.FindProperty(nameof(DbEvent.Version))!
            };
            var compositeIndex = entityType.FindIndex(compositeProperties);
            if (compositeIndex is not null)
            {
                entityType.RemoveIndex(compositeIndex);
            }

            eventBuilder.HasKey(
                @event => new
                {
                    @event.StreamId,
                    @event.StreamType,
                    @event.TenantId,
                    @event.Version
                });
            eventBuilder.HasIndex(@event => @event.Sequence)
                .IsUnique();
        }
    }

    private class BetaPostgresContext(DbContextOptions options)
        : MigrationContractContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // Both previous schemas used the default (TypeName, Sequence) B-tree.
            ModelBuilderExtensions.ConfigureEventStoreModel(modelBuilder);
            modelBuilder.Entity<DbEvent>().Property(e => e.Data).HasColumnType("jsonb");
            modelBuilder.Entity<DbEvent>().Property(e => e.Headers).HasColumnType("jsonb");
            modelBuilder.Entity<DbSnapshot>().Property(e => e.Data).HasColumnType("jsonb");
            ConfigureBetaOutbox(modelBuilder, postgres: true);
        }
    }

    private sealed class PreviousPostgresContext(DbContextOptions options)
        : BetaPostgresContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            ConfigurePreviousEventKey(modelBuilder);
        }
    }

    private sealed class CurrentPostgresContext(DbContextOptions options)
        : MigrationContractContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            PostgresExtensions.UseEventStore(modelBuilder);
            PostgresExtensions.UseEntityOutbox(modelBuilder);
        }
    }

    private class BetaSqlServerContext(DbContextOptions options)
        : MigrationContractContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // Both previous schemas indexed (TypeName, Sequence) on SQL Server.
            ModelBuilderExtensions.ConfigureEventStoreModel(modelBuilder);
            ConfigureBetaOutbox(modelBuilder, postgres: false);
        }
    }

    private sealed class PreviousSqlServerContext(DbContextOptions options)
        : BetaSqlServerContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            ConfigurePreviousEventKey(modelBuilder);
        }
    }

    private sealed class CurrentSqlServerContext(DbContextOptions options)
        : MigrationContractContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            SqlServerExtensions.UseEventStore(modelBuilder);
            SqlServerExtensions.UseEntityOutbox(modelBuilder);
        }
    }

    private sealed class CurrentSqliteContext(DbContextOptions options)
        : MigrationContractContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            SqliteExtensions.UseEventStore(modelBuilder);
            SqliteExtensions.UseEntityOutbox(modelBuilder);
        }
    }
}
