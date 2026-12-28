using EventStoreCore;
using Microsoft.EntityFrameworkCore;

namespace EventStoreCore.Postgres;

/// <summary>
/// Postgres-specific EF Core model configuration for the event store.
/// </summary>
public static class ModelBuilderExtensions
{
    /// <summary>
    /// Configures the event store schema using Postgres column types and commit-order lock metadata.
    /// </summary>
    /// <remarks>
    /// PostgreSQL indexes logical event names with a hash index for equality filters.
    /// The full name remains in <c>Events.TypeName</c> and <c>Sequence</c> defines the read order.
    /// </remarks>
    /// <param name="modelBuilder">The model builder.</param>
    public static void UseEventStore(this ModelBuilder modelBuilder)
    {
        // A B-tree entry containing the full name can exceed PostgreSQL's index row size limit.
        global::EventStoreCore.ModelBuilderExtensions.ConfigureEventStoreModel(modelBuilder,
            entity => entity.HasIndex(e => e.TypeName).HasMethod("hash"));
        ConfigureCommitOrderedSequences(modelBuilder, includesEvents: true, includesOutbox: false);

        modelBuilder.Entity<DbEvent>(entity =>
        {
            entity.Property(e => e.Data)
                .HasColumnType("jsonb");

            entity.Property(e => e.Headers)
                .HasColumnType("jsonb");
        });

        modelBuilder.Entity<DbSnapshot>(entity =>
        {
            entity.Property(e => e.Data)
                .HasColumnType("jsonb");
        });

    }

    /// <summary>
    /// Configures only the standalone EF entity-outbox schema using Postgres column types and commit-order lock metadata.
    /// </summary>
    /// <remarks>
    /// Outbox event names remain <c>text</c>. A hash index supports equality filters
    /// without storing the full name in a B-tree entry.
    /// </remarks>
    /// <param name="modelBuilder">The model builder.</param>
    public static void UseEntityOutbox(this ModelBuilder modelBuilder)
    {
        global::EventStoreCore.ModelBuilderExtensions.ConfigureEntityOutboxModel(modelBuilder,
            entity => entity.HasIndex(message => message.TypeName).HasMethod("hash"));
        ConfigureCommitOrderedSequences(modelBuilder, includesEvents: false, includesOutbox: true);
        ConfigureOutboxProviderTypes(modelBuilder);
    }

    private static void ConfigureCommitOrderedSequences(
        ModelBuilder modelBuilder,
        bool includesEvents,
        bool includesOutbox)
    {
        modelBuilder.Model.SetAnnotation(
            SequenceCommitOrder.AcquireLockSqlAnnotation,
            "SELECT pg_advisory_xact_lock(1163281236, 1397048149)");
        if (includesEvents)
        {
            modelBuilder.Model.SetAnnotation(
                SequenceCommitOrder.EventsInsertMarkerAnnotation,
                "INSERT INTO \"Events\"");
        }

        if (includesOutbox)
        {
            modelBuilder.Model.SetAnnotation(
                SequenceCommitOrder.OutboxInsertMarkerAnnotation,
                "INSERT INTO \"OutboxMessages\"");
        }
    }

    private static void ConfigureOutboxProviderTypes(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DbOutboxMessage>(entity =>
        {
            entity.Property(message => message.Data)
                .HasColumnType("jsonb");
            entity.Property(message => message.SourceEntityKey)
                .HasColumnType("jsonb");
        });
    }
}
