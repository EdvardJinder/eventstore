using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlServerExtensions = EventStoreCore.SqlServer.ModelBuilderExtensions;

namespace EventStoreCore.Tests;

public partial class ProviderBehaviorTests
{
    [Theory]
    [InlineData("pay", "PAY")]
    [InlineData("pay", "pay ")]
    [InlineData("pay ", "pay")]
    [InlineData("", " ")]
    public async Task SqlServer_RejectsAmbiguousStreamAppendsBeforeSaving(string storedType, string requestedType)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        await using var db = CreateContext(ProviderKind.SqlServer);
        await db.Database.EnsureCreatedAsync(ct);
        db.Streams.StartStream(storedType, id, tenant, new SampleEvent { Name = "seed" });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var unrelated = new UnrelatedEntity { Id = Guid.NewGuid() };
        db.Add(unrelated);
        var payload = new SampleEvent { Name = "next" }.WithEventId(Guid.NewGuid());
        var operation = new AppendOperation(id, ExpectedVersion.Any, [payload])
        {
            TenantId = tenant, StreamType = requestedType
        };

        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Streams.AppendAsync(operation, ct));
        Assert.Contains("stream type", conflict.Message, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.Streams.AppendAsync(requestedType, id, tenant, ExpectedVersion.Exact(1), [payload], ct));
        Assert.Equal(EntityState.Added, db.Entry(unrelated).State);
        Assert.Single(db.ChangeTracker.Entries(), e => e.State != EntityState.Unchanged);
        Assert.Equal(1, (await db.Streams.FetchForReadingAsync(storedType, id, tenant, ct))!.Version);

        // The rejected attempt must neither reserve the ID nor prevent an exact retry.
        var correct = new AppendOperation(id, ExpectedVersion.Any, [payload])
        {
            TenantId = tenant, StreamType = storedType
        };
        var result = await db.Streams.AppendAsync(correct, ct);
        Assert.Equal(storedType, result.StreamType);
        Assert.Equal(2, result.CurrentVersion);
        await using var retry = CreateContext(ProviderKind.SqlServer);
        Assert.True((await retry.Streams.AppendAsync(correct, ct)).WasAlreadyCommitted);
        await Assert.ThrowsAsync<EventStoreIdempotencyConflictException>(() => retry.Streams.AppendAsync(operation, ct));
        Assert.Empty(await retry.Set<UnrelatedEntity>().ToListAsync(ct));
        await db.Database.EnsureDeletedAsync(ct);
    }

    [Theory]
    [InlineData("PAY")]
    [InlineData("pay ")]
    public async Task SqlServer_AmbiguousStreamReadsReturnNoMatch(string requestedType)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        await using var provider = new ServiceCollection()
            .AddDbContext<SqlServerContext>(o => o.UseSqlServer(_sqlServerFixture.ConnectionString))
            .AddEventStore(b =>
            {
                b.ExistingDbContext<SqlServerContext>();
                b.UseSnapshots(s => s
                    .For<SampleState>("pay", o => o.Interval = 1)
                    .For<SampleState>(requestedType, o =>
                    {
                        o.SchemaVersion = 2;
                        o.OnSchemaMismatch = SnapshotSchemaMismatchBehavior.Throw;
                    }));
            }).BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SqlServerContext>();
        await db.Database.EnsureCreatedAsync(ct);
        db.Streams.StartStream("pay", id, tenant, new SampleEvent { Name = "seed" });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        Assert.Null(await db.Streams.FetchForReadingAsync(requestedType, id, tenant, ct));
        Assert.Null(await db.Streams.FetchForReadingAsync(requestedType, id, tenant, 1L, ct));
        Assert.Null(await db.Streams.FetchForReadingAsync<SampleState>(requestedType, id, tenant, ct));
        Assert.Null(await db.Streams.FetchForReadingAsync<SampleState>(requestedType, id, tenant, 1L, ct));
        Assert.Null(await db.Streams.FetchForWritingAsync(requestedType, id, tenant, ct));
        Assert.Null(await db.Streams.FetchForWritingAsync<SampleState>(requestedType, id, tenant, ct));
        Assert.Null(await db.Streams.ReadPageAsync(requestedType, id, tenant, new StreamReadOptions(), ct));
        Assert.Empty(db.ChangeTracker.Entries());

        // The same names remain usable with a distinct ID or tenant.
        db.Streams.StartStream(requestedType, id, Guid.NewGuid(), new SampleEvent { Name = "other" });
        db.Streams.StartStream(requestedType, Guid.NewGuid(), tenant, new SampleEvent { Name = "other" });
        await db.SaveChangesAsync(ct);
        Assert.Single((await db.Streams.FetchForWritingAsync("pay", id, tenant, ct))!.Events);
        await db.Database.EnsureDeletedAsync(ct);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task StreamTypeFilters_ApplyOrdinalComparisonBeforePaging(ProviderKind provider)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateContext(provider);
        await db.Database.EnsureCreatedAsync(ct);
        var tenant = Guid.NewGuid();
        foreach (var name in new[] { "PAY", "pay ", "pay", "other", "pay  ", "PAY" })
        {
            db.Streams.StartStream(name, Guid.NewGuid(), tenant, new SampleEvent { Name = name });
            await db.SaveChangesAsync(ct);
        }

        var options = new EventLogReadOptions { TenantId = tenant, StreamTypes = ["pay", "pay  "], MaxCount = 1 };
        var page = await db.EventLog.ReadPageAsync(options, ct);
        Assert.Equal("pay", Assert.Single(page.Events).StreamType);
        Assert.NotNull(page.NextSequence);
        options.AfterSequence = page.NextSequence.Value;
        page = await db.EventLog.ReadPageAsync(options, ct);
        Assert.Equal("pay  ", Assert.Single(page.Events).StreamType);
        Assert.Null(page.NextSequence);

        var projection = new ProjectionOptions();
        projection.IncludeStreamType("pay");
        projection.IncludeStreamType("pay  ");
        projection.IncludeTenant(tenant);
        var batch = await projection.ApplyPersistedFilters(db.Set<DbEvent>(), db)
            .OrderBy(e => e.Sequence).Take(2).Select(e => e.StreamType).ToListAsync(ct);
        Assert.Equal(["pay", "pay  "], batch);
        await db.Database.EnsureDeletedAsync(ct);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task StoredEventNameFilters_MatchExactlyBeforePagingAndRecovery(ProviderKind provider)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateContext(provider);
        await db.Database.EnsureCreatedAsync(ct);
        var tenant = Guid.NewGuid();
        var longName = new string('x', 4001);
        foreach (var name in new[] { "PAY", "pay ", "pay", longName + " ", longName })
        {
            db.Streams.StartStream("orders", Guid.NewGuid(), tenant, new SampleEvent { Name = name });
            db.ChangeTracker.Entries<DbEvent>().Single(e => e.State == EntityState.Added).Entity.TypeName = name;
            await db.SaveChangesAsync(ct);
        }

        var projection = new ProjectionOptions();
        projection.IncludeLogicalEventType("pay");
        projection.IncludeLogicalEventType(longName);
        projection.IncludeTenant(tenant);
        var batch = await projection.ApplyPersistedFilters(db.Set<DbEvent>(), db)
            .OrderBy(e => e.Sequence).Take(2).Select(e => e.TypeName).ToListAsync(ct);
        Assert.Equal(["pay", longName], batch);

        var options = new EventLogReadOptions { TenantId = tenant, EventTypes = ["pay", longName], MaxCount = 1 };
        var first = await db.EventLog.ReadPageAsync(options, ct);
        Assert.Equal("pay", Assert.Single(first.Events).TypeName);
        Assert.NotNull(first.NextSequence);
        options.AfterSequence = first.NextSequence.Value;
        var last = await db.EventLog.ReadPageAsync(options, ct);
        Assert.Equal(longName, Assert.Single(last.Events).TypeName);
        Assert.Null(last.NextSequence);
        await db.Database.EnsureDeletedAsync(ct);
    }

    [Fact]
    public async Task SqlServer_CaseSensitiveKeysKeepStreamsAndSnapshotsSeparateInOneContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(_sqlServerFixture.ConnectionString)
        {
            InitialCatalog = "CaseSensitiveStreams"
        }.ConnectionString;
        await using var provider = new ServiceCollection()
            .AddDbContext<CaseSensitiveContext>(o => o.UseSqlServer(connectionString))
            .AddEventStore(b =>
            {
                b.ExistingDbContext<CaseSensitiveContext>();
                b.UseSnapshots(s => s
                    .For<SampleState>("pay", o => o.Interval = 1)
                    .For<SampleState>("PAY", o => o.Interval = 1));
            }).BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaseSensitiveContext>();
        await db.Database.EnsureCreatedAsync(ct);
        var id = Guid.NewGuid();
        foreach (var name in new[] { "pay", "PAY" })
        {
            var operation = new AppendOperation(id, ExpectedVersion.Any,
                [new SampleEvent { Name = name }.WithEventId(Guid.NewGuid())]) { StreamType = name };
            Assert.Equal(1, (await db.Streams.AppendAsync(operation, ct)).CurrentVersion);
            Assert.True((await db.Streams.AppendAsync(operation, ct)).WasAlreadyCommitted);
        }

        foreach (var name in new[] { "pay", "PAY" })
        {
            var writable = await db.Streams.FetchForWritingAsync(name, id, ct);
            Assert.Equal(name, Assert.Single(writable!.Events).StreamType);
            var fromSnapshot = await db.Streams.FetchForReadingAsync<SampleState>(name, id, ct);
            Assert.Empty(fromSnapshot!.Events);
            Assert.Equal(name, fromSnapshot.State.Name);
        }
        await db.Database.EnsureDeletedAsync(ct);
    }

    private sealed class CaseSensitiveContext(DbContextOptions<CaseSensitiveContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.UseCollation("Latin1_General_100_BIN2");
            SqlServerExtensions.UseEventStore(builder);
        }
    }

    private sealed class SampleState : IState
    {
        public string Name { get; set; } = string.Empty;
        public void Apply(IEvent @event) => Name = ((SampleEvent)@event.Data).Name;
    }
}
