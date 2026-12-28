using System.Data.Common;
using EventStoreCore;
using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using PostgresExtensions = EventStoreCore.Postgres.ModelBuilderExtensions;
using SqlServerExtensions = EventStoreCore.SqlServer.ModelBuilderExtensions;

namespace EventStoreCore.Tests;

public partial class ProviderBehaviorTests : IClassFixture<PostgresFixture>, IClassFixture<SqlServerFixture>
{
    private readonly PostgresFixture _postgresFixture;
    private readonly SqlServerFixture _sqlServerFixture;

    public ProviderBehaviorTests(
        PostgresFixture postgresFixture,
        SqlServerFixture sqlServerFixture)
    {
        _postgresFixture = postgresFixture;
        _sqlServerFixture = sqlServerFixture;
    }

    public enum ProviderKind
    {
        Postgres,
        SqlServer
    }

    public static IEnumerable<object[]> Providers =>
    [
        [ProviderKind.Postgres],
        [ProviderKind.SqlServer]
    ];

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task EventStore_WritesAndReads(ProviderKind provider)
    {
        await using var context = CreateContext(provider);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var store = new DbContextEventStore(context);
        var streamId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        store.StartStream(streamId, tenantId, events: new SampleEvent { Name = "Hello" });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var stream = await store.FetchForReadingAsync(streamId, tenantId, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(stream);
        Assert.Single(stream!.Events);

        await context.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task CompactAppend_DoesNotMaterializeExistingEvents(ProviderKind provider)
    {
        var ct = TestContext.Current.CancellationToken;
        var counter = new EventMaterializationCounter();
        await using var context = CreateContext(provider, counter);
        await context.Database.EnsureCreatedAsync(ct);
        var id = Guid.NewGuid();
        context.Streams.StartStream(id, events: Enumerable.Range(1, 100).Select(i => new SampleEvent { Name = i.ToString() }));
        await context.SaveChangesAsync(ct);
        context.ChangeTracker.Clear();

        var first = await context.Streams.AppendAsync(new AppendOperation(
            id, ExpectedVersion.Exact(100), [new SampleEvent { Name = "101" }]), ct);
        Assert.Equal(101, Assert.Single(first.Events).StreamVersion);
        Assert.Equal(0, counter.Count);
        context.ChangeTracker.Clear();

        var operation = new AppendOperation(id, ExpectedVersion.Exact(101),
            [
                new SampleEvent { Name = "102" }.WithEventId(Guid.NewGuid()),
                new SampleEvent { Name = "103" }.WithEventId(Guid.NewGuid())
            ]);
        var second = await context.Streams.AppendAsync(operation, ct);
        Assert.Equal(101, second.PreviousVersion);
        Assert.Equal(103, second.CurrentVersion);
        Assert.Equal([102L, 103L], second.Events.Select(e => e.StreamVersion));
        Assert.Equal(0, counter.Count);
        Assert.Equal(2, context.ChangeTracker.Entries<DbEvent>().Count());

        var retry = await context.Streams.AppendAsync(operation, ct);
        Assert.True(retry.WasAlreadyCommitted);
        Assert.Equal(second.Events, retry.Events);
        Assert.Equal(2, counter.Count);

        var full = await context.Streams.AppendAsync(
            id, ExpectedVersion.Exact(103), [new SampleEvent { Name = "104" }], ct);
        Assert.Equal(Enumerable.Range(1, 104).Select(i => (long)i), full.Events.Select(e => e.Version));
        await context.Database.EnsureDeletedAsync(ct);
    }

    private sealed class EventMaterializationCounter : IMaterializationInterceptor
    {
        public int Count { get; private set; }

        public object InitializedInstance(MaterializationInterceptionData data, object entity)
        {
            if (entity is DbEvent)
            {
                Count++;
            }

            return entity;
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task EventStore_ReadsLargeStreamsAcrossPageBoundaries(ProviderKind provider)
    {
        await using var context = CreateContext(provider);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var store = new DbContextEventStore(context);
        var streamId = Guid.NewGuid();
        store.StartStream(
            streamId,
            events: Enumerable.Range(1, 105).Select(i => new SampleEvent { Name = i.ToString() }));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var page = await store.ReadPageAsync(
            streamId,
            new StreamReadOptions { FromVersion = 33, ToVersion = 97, MaxCount = 32 },
            TestContext.Current.CancellationToken);

        Assert.NotNull(page);
        Assert.Equal(Enumerable.Range(33, 32).Select(x => (long)x), page.Events.Select(x => x.Version));
        Assert.Equal(65, page.NextVersion);
        Assert.Equal(105, page.StreamVersion);

        await context.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task EventStore_ReadsTheGlobalLogAcrossStreams(ProviderKind provider)
    {
        await using var context = CreateContext(provider);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        context.Streams.StartStream(
            "orders",
            Guid.NewGuid(),
            events: new SampleEvent { Name = "first" });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        context.Streams.StartStream(
            "customers",
            Guid.NewGuid(),
            events: new SampleEvent { Name = "second" });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var page = await context.EventLog.ReadPageAsync(
            new EventLogReadOptions { MaxCount = 10 },
            TestContext.Current.CancellationToken);

        Assert.Equal(2, page.Events.Count);
        Assert.True(page.Events[0].Sequence < page.Events[1].Sequence);
        Assert.Equal(["orders", "customers"], page.Events.Select(@event => @event.StreamType));
        Assert.Equal(page.Events[1].Sequence, page.HeadSequence);

        await context.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task CallerEventId_ExactRetrySucceedsAndConflictingReuseIsRejected(ProviderKind provider)
    {
        await using var context = CreateContext(provider);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var streamId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var exact = new AppendOperation(
            streamId,
            ExpectedVersion.NoStream,
            [new SampleEvent { Name = "original" }.WithEventId(eventId)]);

        var first = await context.Streams.AppendAsync(exact, TestContext.Current.CancellationToken);
        await context.Streams.AppendAsync(
            streamId,
            ExpectedVersion.Exact(1),
            [new SampleEvent { Name = "later" }],
            TestContext.Current.CancellationToken);
        var retry = await context.Streams.AppendAsync(exact, TestContext.Current.CancellationToken);
        var conflict = await Assert.ThrowsAsync<EventStoreIdempotencyConflictException>(() =>
            context.Streams.AppendAsync(
                new AppendOperation(
                    streamId,
                    ExpectedVersion.NoStream,
                    [new SampleEvent { Name = "different" }.WithEventId(eventId)]),
                TestContext.Current.CancellationToken));

        Assert.False(first.WasAlreadyCommitted);
        Assert.True(retry.WasAlreadyCommitted);
        Assert.Equal(first.Events, retry.Events);
        Assert.Equal(eventId, conflict.EventId);
        Assert.Equal(1, retry.CurrentVersion);

        var stream = await context.Streams.FetchForReadingAsync(
            streamId,
            TestContext.Current.CancellationToken);
        Assert.Equal(2, stream!.Version);

        await context.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task CallerEventId_RequiresEveryEventInTheBatchToBeIdentified(
        ProviderKind provider)
    {
        await using var context = CreateContext(provider);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var operation = new AppendOperation(
            Guid.NewGuid(),
            ExpectedVersion.NoStream,
            [
                new SampleEvent { Name = "identified" }.WithEventId(Guid.NewGuid()),
                new SampleEvent { Name = "generated" }
            ]);

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => context.Streams.AppendAsync(
                operation,
                TestContext.Current.CancellationToken));

        Assert.Contains("Every event", exception.Message, StringComparison.Ordinal);
        await context.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task AppendOperation_PreservesUnrelatedPendingChanges(
        ProviderKind provider)
    {
        await using var context = CreateContext(provider);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var unrelated = new UnrelatedEntity
        {
            Id = Guid.NewGuid(),
            Name = "persisted"
        };
        context.Add(unrelated);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        unrelated.Name = "pending";
        var pendingStreamId = Guid.NewGuid();
        context.Streams.StartStream(
            pendingStreamId,
            events: [new SampleEvent { Name = "pending" }]);

        var committedStreamId = Guid.NewGuid();
        await context.Streams.AppendAsync(
            new AppendOperation(
                committedStreamId,
                ExpectedVersion.NoStream,
                [
                    new SampleEvent { Name = "committed" }
                        .WithEventId(Guid.NewGuid())
                ]),
            TestContext.Current.CancellationToken);

        Assert.Equal(EntityState.Modified, context.Entry(unrelated).State);
        Assert.Equal("pending", unrelated.Name);
        Assert.Contains(
            context.ChangeTracker.Entries<DbStream>(),
            entry =>
                entry.Entity.Id == pendingStreamId
                && entry.State == EntityState.Added);

        await using (var beforePendingSave = CreateContext(provider))
        {
            Assert.Equal(
                "persisted",
                await beforePendingSave.Set<UnrelatedEntity>()
                    .AsNoTracking()
                    .Where(entity => entity.Id == unrelated.Id)
                    .Select(entity => entity.Name)
                    .SingleAsync(TestContext.Current.CancellationToken));
            Assert.False(
                await beforePendingSave.Set<DbStream>()
                    .AnyAsync(
                        stream => stream.Id == pendingStreamId,
                        TestContext.Current.CancellationToken));
            Assert.True(
                await beforePendingSave.Set<DbStream>()
                    .AnyAsync(
                        stream => stream.Id == committedStreamId,
                        TestContext.Current.CancellationToken));
        }

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        await using (var afterPendingSave = CreateContext(provider))
        {
            Assert.Equal(
                "pending",
                await afterPendingSave.Set<UnrelatedEntity>()
                    .AsNoTracking()
                    .Where(entity => entity.Id == unrelated.Id)
                    .Select(entity => entity.Name)
                    .SingleAsync(TestContext.Current.CancellationToken));
            Assert.True(
                await afterPendingSave.Set<DbStream>()
                    .AnyAsync(
                        stream => stream.Id == pendingStreamId,
                        TestContext.Current.CancellationToken));
        }

        await context.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task IdempotentAppend_ConcurrentExactRetriesCommitOnce(ProviderKind provider)
    {
        await using (var setup = CreateContext(provider))
        {
            await setup.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        }

        var streamId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var operation = new AppendOperation(
            streamId,
            ExpectedVersion.NoStream,
            [new SampleEvent { Name = "once" }.WithEventId(eventId)]);

        async Task<AppendResult> AppendFromNewContext()
        {
            await using var writer = CreateContext(provider);
            return await writer.Streams.AppendAsync(operation, TestContext.Current.CancellationToken);
        }

        var results = await Task.WhenAll(AppendFromNewContext(), AppendFromNewContext());

        Assert.Single(results, result => !result.WasAlreadyCommitted);
        Assert.Single(results, result => result.WasAlreadyCommitted);
        Assert.Equal(results[0].Events, results[1].Events);

        await using var verification = CreateContext(provider);
        var stream = await verification.Streams.FetchForReadingAsync(
            streamId,
            TestContext.Current.CancellationToken);
        Assert.Single(stream!.Events);
        await verification.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(ProviderKind.Postgres, ExpectedVersionMode.NoStream)]
    [InlineData(ProviderKind.Postgres, ExpectedVersionMode.Exact)]
    [InlineData(ProviderKind.Postgres, ExpectedVersionMode.StreamExists)]
    [InlineData(ProviderKind.Postgres, ExpectedVersionMode.Any)]
    [InlineData(ProviderKind.SqlServer, ExpectedVersionMode.NoStream)]
    [InlineData(ProviderKind.SqlServer, ExpectedVersionMode.Exact)]
    [InlineData(ProviderKind.SqlServer, ExpectedVersionMode.StreamExists)]
    [InlineData(ProviderKind.SqlServer, ExpectedVersionMode.Any)]
    public async Task IdempotentAppend_RecoversCommitBetweenEventIdAndStreamReads(
        ProviderKind provider, ExpectedVersionMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var writer = CreateContext(provider);
        await writer.Database.EnsureCreatedAsync(ct);
        var streamId = Guid.NewGuid();
        var existingStream = mode != ExpectedVersionMode.NoStream;
        if (existingStream)
        {
            await writer.Streams.AppendAsync(
                streamId, ExpectedVersion.NoStream, [new SampleEvent { Name = "seed" }], ct);
        }

        var operation = new AppendOperation(
            streamId,
            mode switch
            {
                ExpectedVersionMode.NoStream => ExpectedVersion.NoStream,
                ExpectedVersionMode.Exact => ExpectedVersion.Exact(1),
                ExpectedVersionMode.StreamExists => ExpectedVersion.StreamExists,
                ExpectedVersionMode.Any => ExpectedVersion.Any,
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            },
            [
                new SampleEvent { Name = "first" }.WithEventId(Guid.NewGuid()),
                new SampleEvent { Name = "second" }.WithEventId(Guid.NewGuid())
            ]);
        var commit = new CommitBeforeStreamRead(() => writer.Streams.AppendAsync(operation, ct));
        await using var retry = CreateContext(provider, commit);

        var result = await retry.Streams.AppendAsync(operation, ct);

        Assert.NotNull(commit.Result);
        Assert.False(commit.Result.WasAlreadyCommitted);
        Assert.True(result.WasAlreadyCommitted);
        Assert.Equal(commit.Result.PreviousVersion, result.PreviousVersion);
        Assert.Equal(commit.Result.CurrentVersion, result.CurrentVersion);
        Assert.Equal(commit.Result.Events, result.Events);
        Assert.False(retry.ChangeTracker.HasChanges());
        Assert.Equal(existingStream ? 3 : 2, await writer.Set<DbEvent>().CountAsync(e => e.StreamId == streamId, ct));
        await writer.Database.EnsureDeletedAsync(ct);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task IdempotentAppend_RejectsConflictingCommitsBetweenEventIdAndStreamReads(ProviderKind provider)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var writer = CreateContext(provider);
        await writer.Database.EnsureCreatedAsync(ct);

        var tenantId = Guid.NewGuid();
        async Task<AppendResult> Race(Guid winningId, params object[] competingEvents)
        {
            var streamId = Guid.NewGuid();
            var winner = new AppendOperation(streamId, ExpectedVersion.NoStream,
                [new SampleEvent { Name = "winner" }.WithEventId(winningId)]) { TenantId = tenantId };
            var competitor = new AppendOperation(streamId, ExpectedVersion.NoStream, competingEvents)
            {
                TenantId = tenantId
            };
            var commit = new CommitBeforeStreamRead(() => writer.Streams.AppendAsync(winner, ct));
            await using var competing = CreateContext(provider, commit);
            return await competing.Streams.AppendAsync(competitor, ct);
        }

        var otherWriter = await Assert.ThrowsAsync<EventStoreConcurrencyException>(
            () => Race(Guid.NewGuid(), new SampleEvent { Name = "different" }.WithEventId(Guid.NewGuid())));
        Assert.Equal(ExpectedVersion.NoStream, otherWriter.ExpectedVersion);
        Assert.Equal(1, otherWriter.ActualVersion);

        var reusedId = Guid.NewGuid();
        var conflict = await Assert.ThrowsAsync<EventStoreIdempotencyConflictException>(
            () => Race(reusedId, new SampleEvent { Name = "different" }.WithEventId(reusedId)));
        Assert.Equal(reusedId, conflict.EventId);

        var sharedId = Guid.NewGuid();
        var partial = await Assert.ThrowsAsync<EventStoreIdempotencyConflictException>(
            () => Race(sharedId,
                new SampleEvent { Name = "new" }.WithEventId(Guid.NewGuid()),
                new SampleEvent { Name = "winner" }.WithEventId(sharedId)));
        Assert.Equal(sharedId, partial.EventId);
        Assert.Equal(3, await writer.Set<DbEvent>().CountAsync(e => e.TenantId == tenantId, ct));
        await writer.Database.EnsureDeletedAsync(ct);
    }

    // Let the other context commit after the ID lookup missed, before EF reads the stream.
    private sealed class CommitBeforeStreamRead(Func<Task<AppendResult>> commit) : DbCommandInterceptor
    {
        public AppendResult? Result { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Result is null && command.CommandText.Contains("Streams", StringComparison.Ordinal))
            {
                Result = await commit();
            }

            return result;
        }
    }

    private DbContext CreateContext(ProviderKind provider, params IInterceptor[] interceptors)
    {
        return provider switch
        {
            ProviderKind.Postgres => new PostgresContext(new DbContextOptionsBuilder<PostgresContext>()
                .UseNpgsql(_postgresFixture.ConnectionString)
                .AddInterceptors(interceptors)
                .Options),
            ProviderKind.SqlServer => new SqlServerContext(new DbContextOptionsBuilder<SqlServerContext>()
                .UseSqlServer(_sqlServerFixture.ConnectionString)
                .AddInterceptors(interceptors)
                .Options),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
        };
    }


    private sealed class PostgresContext : DbContext
    {
        public PostgresContext(DbContextOptions<PostgresContext> options) : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            PostgresExtensions.UseEventStore(modelBuilder);
            modelBuilder.Entity<UnrelatedEntity>();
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
            modelBuilder.Entity<UnrelatedEntity>();
        }
    }

    private sealed class UnrelatedEntity
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }


    private sealed class SampleEvent
    {
        public string Name { get; set; } = string.Empty;
    }
}
