using EventStoreCore.Abstractions;
using EventStoreCore.Sqlite;
using Medallion.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EventStoreCore.Tests;

public sealed class EntityOutboxLegacySchemaTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public async ValueTask InitializeAsync() => await _connection.OpenAsync(_ct);
    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_rows_use_numeric_steps_only_through_the_verified_sequence(bool outboxFirst)
    {
        await using (var original = Services().AddEntityOutbox<Store>(o =>
        {
            o.AddEvent<OldWork>("work");
            o.For<Item>().On(c => c.Added(row => new OldWork(row.Entity.Name)));
        }).BuildServiceProvider())
        {
            await using var oldScope = original.CreateAsyncScope();
            var old = oldScope.ServiceProvider.GetRequiredService<Store>();
            await old.Database.EnsureCreatedAsync(_ct);
            old.Add(new Item { Name = "old" });
            await old.SaveChangesAsync(_ct);
        }

        var services = Services();
        void AddOutbox()
        {
            services.AddEntityOutbox<Store>(o => o.UseLegacySchema("work", throughSequence: 1, schemaVersion: 1));
            services.AddEntityOutbox<Store>(o =>
            {
                o.AddEvent<Work>("work");
                o.For<Item>().On(c => c.Added(row => new Work(row.Entity.Name)));
            });
        }

        if (outboxFirst) AddOutbox();
        services.AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddEvent<Work>("work", 3, e => e
                .AddUpcaster(1, 2, data => data.Replace("Title", "Text"))
                .AddUpcaster(2, 3, data => data.Contains("Text")
                    ? data.Replace("Text", "Name")
                    : throw new InvalidOperationException("Current payload was converted again.")));
        });
        if (!outboxFirst) AddOutbox();
        services.AddEntityOutboxDaemon<Store>(_ => Substitute.For<IDistributedLockProvider>());

        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        db.Add(new Item { Name = "current" });
        await db.SaveChangesAsync(_ct);

        var reader = scope.ServiceProvider.GetRequiredService<IOutboxReader>();
        var messages = await reader.ReadAsync(0, ct: _ct);
        Assert.Equal([1L, 2L], messages.Select(m => m.Sequence));
        Assert.Equal(new Work("old"), messages[0].Data);
        Assert.Equal(new Work("current"), messages[1].Data);
        var stored = await db.Set<DbOutboxMessage>().AsNoTracking().OrderBy(m => m.Sequence).ToArrayAsync(_ct);
        Assert.Equal(stored.Select(m => m.EventId), messages.Select(m => m.Id));
        Assert.Contains("Title", stored[0].Data);
        Assert.Contains("Name", stored[1].Data);

        var daemon = root.GetRequiredService<EntityOutboxDaemon<Store>>();
        var sink = new Sink();
        await using var checkpointScope = root.CreateAsyncScope();
        Assert.Equal(2, await daemon.ProcessNextBatchAsync(checkpointScope, sink, CheckpointScopeKey.Global, _ct));
        Assert.Equal(messages.Select(m => m.Data), sink.Messages.Select(m => m.Data));
    }

    [Fact]
    public async Task Legacy_schema_is_local_to_the_context_and_canonical_logical_name()
    {
        var services = Services();
        services.AddDbContext<OtherStore>(o => o.UseSqlite(_connection));
        services.AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddEvent<Work>("work", 3, e => e
                .AddAlias("work_alias")
                .AddUpcaster<OldWork>("work_old", old => new Work(old.Title))
                .AddUpcaster(2, 3, _ => """{"Name":"converted"}"""));
        });
        services.AddEntityOutbox<Store>(o => o.UseLegacySchema(" WORK ", 3, 2));
        services.AddEntityOutbox<Store>(o => o.UseLegacySchema("work", 3, 2));
        services.AddEntityOutbox<OtherStore>(_ => { });
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        db.AddRange(
            Message("work", """{"Name":"unchanged"}"""),
            Message("work_alias", """{"Name":"alias"}"""),
            Message("work_old", """{"Title":"named"}"""));
        await db.SaveChangesAsync(_ct);

        var first = scope.ServiceProvider.GetRequiredService<IOutboxReader>();
        var other = scope.ServiceProvider.GetRequiredService<EntityOutboxReader<OtherStore>>();
        var messages = await first.ReadAsync(0, ct: _ct);
        Assert.Equal(new Work("converted"), messages[0].Data);
        Assert.Equal(new Work("alias"), messages[1].Data);
        Assert.Equal(new Work("named"), messages[2].Data);
        Assert.Equal(new Work("unchanged"), (await other.ReadAsync(0, ct: _ct))[0].Data);
    }

    [Theory]
    [InlineData(UnknownEventPolicy.Fail, true)]
    [InlineData(UnknownEventPolicy.Skip, false)]
    [InlineData(UnknownEventPolicy.Custom, true)]
    [InlineData(UnknownEventPolicy.Quarantine, false)]
    public async Task Missing_or_failing_conversion_stops_delivery(UnknownEventPolicy policy, bool missing)
    {
        var services = Services();
        services.AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddEvent<Work>("work", 2, e =>
            {
                if (!missing)
                {
                    e.AddUpcaster(1, 2, _ => throw new FormatException("Invalid legacy payload."));
                }
            });
        });
        services.AddEntityOutbox<Store>(o => o.UseLegacySchema("work", 1, 1));
        var customCalled = false;
        services.AddOutboxSubscription<Sink>(o =>
        {
            o.UnknownEventPolicy = policy;
            if (policy == UnknownEventPolicy.Custom)
            {
                o.HandleUnknown((_, _) =>
                {
                    customCalled = true;
                    return ValueTask.CompletedTask;
                });
            }
        });
        services.AddEntityOutboxDaemon<Store>(_ => Substitute.For<IDistributedLockProvider>());
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(_ct);
        db.AddRange(Message("work", """{"Title":"old"}"""), Message("work", """{"Name":"new"}"""));
        await db.SaveChangesAsync(_ct);

        var reader = scope.ServiceProvider.GetRequiredService<IOutboxReader>();
        var error = await Assert.ThrowsAsync<EventMaterializationException>(() => reader.ReadAsync(0, ct: _ct));
        Assert.Equal(1, error.DbEvent?.Sequence);
        if (missing) Assert.Contains("No schema upcaster", error.Message);
        else Assert.IsType<FormatException>(error.InnerException);

        var daemon = root.GetRequiredService<EntityOutboxDaemon<Store>>();
        var sink = new Sink();
        await using var checkpointScope = root.CreateAsyncScope();
        Assert.Equal(0, await daemon.ProcessNextBatchAsync(checkpointScope, sink, CheckpointScopeKey.Global, _ct));
        Assert.Empty(sink.Messages);
        Assert.False(customCalled);
        var checkpoint = await db.Set<DbOutboxSubscription>().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(0, checkpoint.Sequence);
        Assert.Equal(1, checkpoint.FailedEventSequence);
        Assert.Contains(error.Message, checkpoint.LastError);
        Assert.Equal(policy == UnknownEventPolicy.Quarantine
            ? SubscriptionState.DeadLettered
            : SubscriptionState.Faulted, checkpoint.State);
    }

    [Fact]
    public void Registration_requires_a_name_and_positive_sequence_and_version()
    {
        var services = Services();
        Assert.Throws<ArgumentException>(() => services.AddEntityOutbox<Store>(o => o.UseLegacySchema(" ", 1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddEntityOutbox<Store>(o => o.UseLegacySchema("work", 0, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddEntityOutbox<Store>(o => o.UseLegacySchema("work", 1, 0)));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public void Modules_cannot_redefine_a_legacy_rule(long boundary, int version)
    {
        var services = Services();
        services.AddEntityOutbox<Store>(o => o.UseLegacySchema("work", 1, 1));
        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddEntityOutbox<Store>(o => o.UseLegacySchema(" WORK ", boundary, version)));
        Assert.Contains("WORK", error.Message);
        Assert.Contains(nameof(Store), error.Message);
    }

    [Theory]
    [InlineData("unknown", 1)]
    [InlineData("work_alias", 1)]
    [InlineData("work", 2)]
    [InlineData("work", 3)]
    public async Task Reader_requires_a_canonical_name_with_a_newer_stream_schema(string name, int version)
    {
        var services = Services();
        services.AddEntityOutbox<Store>(o => o.UseLegacySchema(name, 1, version));
        services.AddEventStore(b =>
        {
            b.ExistingDbContext<Store>();
            b.AddEvent<Work>("work", 2, e => e.AddAlias("work_alias"));
        });
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IOutboxReader>());
        Assert.Contains(name, error.Message);
        Assert.Contains("canonical", error.Message);
    }

    private static DbOutboxMessage Message(string name, string data) => new()
    {
        EventId = Guid.NewGuid(),
        Type = typeof(Work).AssemblyQualifiedName!,
        TypeName = name,
        Data = data,
        Timestamp = DateTimeOffset.UtcNow
    };

    private sealed class Sink : IOutboxSubscription
    {
        internal List<IOutboxEvent> Messages { get; } = [];

        public Task Handle(IOutboxEvent @event, CancellationToken ct)
        {
            Messages.Add(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class OtherStore(DbContextOptions<OtherStore> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder) => builder.UseEntityOutbox();
    }

    private IServiceCollection Services() => new ServiceCollection()
        .AddLogging()
        .AddDbContext<Store>(o => o.UseSqlite(_connection));

    private sealed record Work(string Name);
    private sealed record OldWork(string Title);
    private sealed class Item
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<Item>();
            builder.UseEventStore();
            builder.UseEntityOutbox();
        }
    }
}
