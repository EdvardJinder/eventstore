using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace EventStoreCore.Tests;

public sealed partial class RelationalMigrationUpgradeTests
{
    [Theory]
    [InlineData("case", false)]
    [InlineData("case", true)]
    [InlineData("spaces", false)]
    [InlineData("spaces", true)]
    [InlineData("length", false)]
    [InlineData("length", true)]
    public async Task SqlServer_checkpoint_keys_preserve_names_and_progress(string scenario, bool fromBeta)
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder().UseSqlServer(_sqlServerFixture.ConnectionString).Options;
        await using var db = new CurrentSqlServerContext(options);
        await db.Database.EnsureDeletedAsync(ct);
        await db.GetService<IRelationalDatabaseCreator>().CreateAsync(ct);

        var tenant = Guid.NewGuid();
        var expected = new List<Checkpoint>
        {
            new("pay", Guid.Empty, 12),
            new("pay", tenant, 23),
            new("pay ", Guid.NewGuid(), 34)
        };
        IModel? source = null;
        if (fromBeta)
        {
            await using var beta = new BetaSqlServerContext(options);
            source = beta.GetService<IDesignTimeModel>().Model;
            await ApplyGeneratedMigrationAsync(beta, null, source, ct);
            foreach (var row in expected)
                row.AddTo(beta);
            await beta.SaveChangesAsync(ct);
        }

        await ApplyGeneratedMigrationAsync(db, source, db.GetService<IDesignTimeModel>().Model, ct);
        if (!fromBeta)
        {
            foreach (var row in expected)
                row.AddTo(db);
            await db.SaveChangesAsync(ct);
        }
        await VerifyStoredRowsAsync();

        var prefix = new string('界', 499);
        string[] names = scenario switch
        {
            "case" => ["PAY", "Pay"],
            "spaces" => ["pay ", "pay  "],
            // 440 UTF-16 units plus the scope and tenant filled the old clustered key.
            "length" => [prefix[..440], prefix[..441], string.Concat(Enumerable.Repeat("💡", 250)),
                prefix + "x", prefix + "y"],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        foreach (var name in names)
        {
            var row = new Checkpoint(name, tenant, 100 + expected.Count);
            row.AddTo(db);
            expected.Add(row);
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        // Reload tracked entities, then let EF generate the UPDATE predicates from the new keys.
        // Only one row in each table may change, including when names differ by a trailing space.
        var target = expected[^1].Name;
        var subscriptions = await db.Set<DbSubscription>().ToArrayAsync(ct);
        var projections = await db.Set<DbProjectionStatus>().ToArrayAsync(ct);
        var outbox = await db.Set<DbOutboxSubscription>().ToArrayAsync(ct);
        Assert.Single(subscriptions, r => r.TenantId == tenant && r.SubscriptionAssemblyQualifiedName == target)
            .Sequence = 200;
        Assert.Single(projections, r => r.TenantId == tenant && r.ProjectionName == target).Position = 200;
        Assert.Single(outbox, r => r.TenantId == tenant && r.SubscriptionAssemblyQualifiedName == target)
            .Sequence = 200;
        await db.SaveChangesAsync(ct);
        expected[^1] = expected[^1] with { Position = 200 };
        await VerifyStoredRowsAsync();

        async Task VerifyStoredRowsAsync()
        {
            Assert.Equivalent(expected.Select(x => x.Subscription()).ToArray(),
                await db.Set<DbSubscription>().AsNoTracking().ToArrayAsync(ct), strict: true);
            Assert.Equivalent(expected.Select(x => x.Projection()).ToArray(),
                await db.Set<DbProjectionStatus>().AsNoTracking().ToArrayAsync(ct), strict: true);
            Assert.Equivalent(expected.Select(x => x.Outbox()).ToArray(),
                await db.Set<DbOutboxSubscription>().AsNoTracking().ToArrayAsync(ct), strict: true);
        }
    }

    private sealed record Checkpoint(string Name, Guid TenantId, long Position)
    {
        private CheckpointScope Scope => TenantId == Guid.Empty ? CheckpointScope.Global : CheckpointScope.Tenant;
        private readonly DateTimeOffset _timestamp = DateTimeOffset.UtcNow;

        public void AddTo(DbContext db) => db.AddRange(Subscription(), Projection(), Outbox());

        public DbSubscription Subscription() => new()
        {
            SubscriptionAssemblyQualifiedName = Name,
            CheckpointScope = Scope,
            TenantId = TenantId,
            Sequence = Position,
            State = SubscriptionState.Faulted,
            LastError = "retry",
            AttemptCount = 2,
            LastAttemptAt = _timestamp,
            NextAttemptAt = _timestamp.AddMinutes(1),
            FailedEventSequence = 201
        };

        public DbProjectionStatus Projection() => new()
        {
            ProjectionName = Name,
            CheckpointScope = Scope,
            TenantId = TenantId,
            Position = Position,
            State = ProjectionState.Paused,
            Version = 3,
            TotalEvents = 300,
            LastProcessedAt = _timestamp,
            RebuildStartedAt = _timestamp.AddDays(-1),
            RebuildCompletedAt = _timestamp.AddHours(-1)
        };

        public DbOutboxSubscription Outbox() => new()
        {
            SubscriptionAssemblyQualifiedName = Name,
            CheckpointScope = Scope,
            TenantId = TenantId,
            Sequence = Position,
            State = SubscriptionState.DeadLettered,
            LastError = "dead letter",
            AttemptCount = 5,
            LastAttemptAt = _timestamp,
            FailedEventSequence = 201
        };
    }
}
