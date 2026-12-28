using EventStoreCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EventStoreCore.SqlServer;

/// <summary>
/// SQL Server-specific EF Core model configuration for the event store.
/// </summary>
public static class ModelBuilderExtensions
{
    /// <summary>
    /// Configures the event store schema using SQL Server column types and commit-order lock metadata.
    /// </summary>
    /// <remarks>
    /// Logical event names retain the <c>nvarchar(max)</c> storage used in 1.0.1.
    /// The sequence index includes the full name as a non-key column.
    /// Stream type lookups use ordinal matching. The existing database key
    /// determines which stream types can coexist for the same ID and tenant.
    /// Scheduler claims, subscriptions and projection statuses use nonclustered keys
    /// with ordinal name comparison. Existing tables require an application migration.
    /// </remarks>
    /// <param name="modelBuilder">The model builder.</param>
    public static void UseEventStore(this ModelBuilder modelBuilder)
    {
        // A string index key would cause EF to narrow existing names to nvarchar(450).
        global::EventStoreCore.ModelBuilderExtensions.ConfigureEventStoreModel(modelBuilder,
            entity => entity.HasIndex(e => e.Sequence).IncludeProperties(e => e.TypeName));
        ConfigureCommitOrderedSequences(modelBuilder, includesEvents: true, includesOutbox: false);
        // Preserve the existing schema, including the database's key collation.
        // SQL lookups and EF relationship fixup must still respect exact stream types.
        modelBuilder.Model.SetAnnotation(StreamIdentity.OrdinalCollation, "Latin1_General_100_BIN2");
        var ordinalStreamType = new ValueComparer<string>(favorStructuralComparisons: false);
        modelBuilder.Entity<DbStream>().Property(e => e.StreamType).Metadata.SetValueComparer(ordinalStreamType);
        modelBuilder.Entity<DbEvent>().Property(e => e.StreamType).Metadata.SetValueComparer(ordinalStreamType);
        modelBuilder.Entity<DbSnapshot>().Property(e => e.StreamType).Metadata.SetValueComparer(ordinalStreamType);
        ConfigureCheckpoint(modelBuilder.Entity<DbSubscription>());
        ConfigureCheckpoint(modelBuilder.Entity<DbProjectionStatus>());

        modelBuilder.Entity<DbEvent>(entity =>
        {
            entity.Property(e => e.TypeName)
                .HasColumnType("nvarchar(max)");

            entity.Property(e => e.Data)
                .HasColumnType("nvarchar(max)");

            entity.Property(e => e.Headers)
                .HasColumnType("nvarchar(max)");
        });

        modelBuilder.Entity<DbSnapshot>(entity =>
        {
            entity.Property(e => e.Data)
                .HasColumnType("nvarchar(max)");
        });

        modelBuilder.Entity<DbSchedulerEventApplication>(entity =>
        {
            const string ordinal = "Latin1_General_100_BIN2";
            entity.Property(x => x.ProviderName).UseCollation(ordinal);
            entity.Property(x => x.RegistrationName).UseCollation(ordinal);

            // Even BIN2 pads strings with spaces for equality. Include the original
            // UTF-16 lengths in the key so trailing spaces remain significant.
            entity.Property(x => x.ProviderNameLength)
                .HasComputedColumnSql("ISNULL(DATALENGTH([ProviderName]) / 2, 0)", stored: true)
                .ValueGeneratedOnAdd();
            entity.Property(x => x.RegistrationNameLength)
                .HasComputedColumnSql("ISNULL(DATALENGTH([RegistrationName]) / 2, 0)", stored: true)
                .ValueGeneratedOnAdd();

            // At maximum length this key needs 1,440 bytes, above the clustered limit of 900.
            entity.HasKey(x => new
            {
                x.ProviderName, x.RegistrationName, x.TenantId, x.EventId,
                x.ProviderNameLength, x.RegistrationNameLength
            }).IsClustered(false);
        });
    }

    /// <summary>
    /// Configures only the standalone EF entity-outbox schema using SQL Server column types and commit-order lock metadata.
    /// </summary>
    /// <remarks>
    /// Outbox event names use <c>nvarchar(max)</c>. The sequence index includes
    /// the full name as a non-key column. The subscription key uses ordinal name
    /// comparison and requires a migration for existing tables.
    /// </remarks>
    /// <param name="modelBuilder">The model builder.</param>
    public static void UseEntityOutbox(this ModelBuilder modelBuilder)
    {
        global::EventStoreCore.ModelBuilderExtensions.ConfigureEntityOutboxModel(modelBuilder,
            entity => entity.HasIndex(message => message.Sequence).IncludeProperties(message => message.TypeName));
        ConfigureCommitOrderedSequences(modelBuilder, includesEvents: false, includesOutbox: true);
        ConfigureOutboxProviderTypes(modelBuilder);
        ConfigureCheckpoint(modelBuilder.Entity<DbOutboxSubscription>());
    }

    private static void ConfigureCheckpoint<TEntity>(EntityTypeBuilder<TEntity> entity) where TEntity : class
    {
        var name = CheckpointNames.NameProperty<TEntity>();
        // SQL Server's default EF key comparer also folds case in the change tracker.
        entity.Property<string>(name)
            .HasMaxLength(500)
            .UseCollation("Latin1_General_100_BIN2")
            .Metadata.SetValueComparer(new ValueComparer<string>(favorStructuralComparisons: false));

        // BIN2 still pads trailing spaces. Both lookups and EF writes need the original length.
        entity.Property<int>(CheckpointNames.LengthProperty)
            .HasComputedColumnSql($"ISNULL(DATALENGTH([{name}]) / 2, 0)", stored: true)
            .ValueGeneratedOnAdd();

        // The full key is 1,024 bytes, above the 900-byte clustered index limit.
        entity.HasKey(name, nameof(DbSubscription.CheckpointScope), nameof(DbSubscription.TenantId), CheckpointNames.LengthProperty)
            .IsClustered(false);
    }

    private static void ConfigureCommitOrderedSequences(
        ModelBuilder modelBuilder,
        bool includesEvents,
        bool includesOutbox)
    {
        modelBuilder.Model.SetAnnotation(
            SequenceCommitOrder.AcquireLockSqlAnnotation,
            """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = N'EventStoreCore.SequenceCommitOrder',
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = -1;
            IF @result < 0
                THROW 51000, 'Could not acquire the EventStoreCore sequence commit-order lock.', 1;
            """);
        if (includesEvents)
        {
            modelBuilder.Model.SetAnnotation(
                SequenceCommitOrder.EventsInsertMarkerAnnotation,
                "INSERT INTO [Events]");
        }

        if (includesOutbox)
        {
            modelBuilder.Model.SetAnnotation(
                SequenceCommitOrder.OutboxInsertMarkerAnnotation,
                "INSERT INTO [OutboxMessages]");
        }
    }

    private static void ConfigureOutboxProviderTypes(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DbOutboxMessage>(entity =>
        {
            entity.Property(message => message.TypeName)
                .HasColumnType("nvarchar(max)");
            entity.Property(message => message.Data)
                .HasColumnType("nvarchar(max)");
            entity.Property(message => message.SourceEntityKey)
                .HasColumnType("nvarchar(max)");
        });
    }
}
