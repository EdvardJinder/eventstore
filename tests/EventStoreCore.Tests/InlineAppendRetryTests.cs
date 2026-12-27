using EventStoreCore.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace EventStoreCore.Tests;

public sealed class InlineAppendRetryTests(PostgresFixture postgres, SqlServerFixture sqlServer)
    : IClassFixture<PostgresFixture>, IClassFixture<SqlServerFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("postgres", false)]
    [InlineData("sqlserver", false)]
    [InlineData("sqlite", true)]
    [InlineData("postgres", true)]
    [InlineData("sqlserver", true)]
    [InlineData("postgres", true, 1)]
    [InlineData("sqlserver", true, 1)]
    public async Task Recovered_append_does_not_save_a_second_reaction_on_the_next_save(
        string provider, bool keyByEventId, int? maxBatchSize = null)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var beforeSave = new BeforeSave();
        await using var services = CreateServices(provider, connection, beforeSave, maxBatchSize);
        await using var first = services.CreateAsyncScope();
        await using var second = services.CreateAsyncScope();
        var winner = first.ServiceProvider.GetRequiredService<Orders>();
        var retry = second.ServiceProvider.GetRequiredService<Orders>();
        if (provider == "sqlite") await connection.OpenAsync(Token);
        await winner.Database.EnsureCreatedAsync(Token);

        var eventId = Guid.NewGuid();
        var op = new AppendOperation(Guid.NewGuid(), ExpectedVersion.NoStream,
            [new Processed("review", keyByEventId).WithEventId(eventId)]);
        var unrelated = new Reaction();
        retry.Add(unrelated);

        // Both readers have missed the event. Commit the winner before the other context writes.
        beforeSave.Once = () => winner.Streams.AppendAsync(op, Token);
        var recovered = await retry.Streams.AppendAsync(op, Token);

        Assert.True(recovered.WasAlreadyCommitted);
        Assert.False(beforeSave.Committed!.WasAlreadyCommitted);
        Assert.Equal(beforeSave.Committed.PreviousVersion, recovered.PreviousVersion);
        Assert.Equal(beforeSave.Committed.CurrentVersion, recovered.CurrentVersion);
        Assert.Equal(beforeSave.Committed.Events, recovered.Events);
        Assert.Equal(1, second.ServiceProvider.GetRequiredService<Handler>().Calls);
        Assert.Equal(EntityState.Added, retry.Entry(unrelated).State);
        Assert.Same(unrelated, Assert.Single(retry.ChangeTracker.Entries(),
            e => e.State != EntityState.Unchanged).Entity);
        Assert.Equal(1, await winner.Reactions.CountAsync(x => x.EventId == eventId, Token));
        await retry.SaveChangesAsync(Token);

        Assert.False(retry.ChangeTracker.HasChanges());
        Assert.Equal(1, second.ServiceProvider.GetRequiredService<Handler>().Calls);
        Assert.Equal(1, await winner.Reactions.CountAsync(x => x.EventId == eventId, Token));
        Assert.True(await winner.Reactions.AnyAsync(x => x.Id == unrelated.Id, Token));
        Assert.Equal(1, await winner.Set<DbEvent>().CountAsync(x => x.EventId == eventId, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inline_key_collision_requires_the_entire_committed_batch_to_match(bool partialOverlap)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Token);
        var beforeSave = new BeforeSave();
        await using var services = CreateServices("sqlite", connection, beforeSave);
        await using var first = services.CreateAsyncScope();
        await using var second = services.CreateAsyncScope();
        var winner = first.ServiceProvider.GetRequiredService<Orders>();
        var retry = second.ServiceProvider.GetRequiredService<Orders>();
        await winner.Database.EnsureCreatedAsync(Token);

        var streamId = Guid.NewGuid();
        var firstEvent = new Processed("first", true).WithEventId(Guid.NewGuid());
        var secondId = Guid.NewGuid();
        var committed = new AppendOperation(streamId, ExpectedVersion.NoStream,
            [firstEvent, new Processed("second", true).WithEventId(secondId)]);
        var conflicting = new AppendOperation(streamId, ExpectedVersion.NoStream,
            [firstEvent, new Processed("changed", true).WithEventId(partialOverlap ? Guid.NewGuid() : secondId)]);
        beforeSave.Once = () => winner.Streams.AppendAsync(committed, Token);

        var conflict = await Assert.ThrowsAsync<EventStoreIdempotencyConflictException>(
            () => retry.Streams.AppendAsync(conflicting, Token));

        var failure = Assert.IsType<DbUpdateException>(conflict.InnerException);
        Assert.IsType<Reaction>(Assert.Single(failure.Entries).Entity);
        Assert.False(retry.ChangeTracker.HasChanges());
        Assert.Equal(0, await retry.SaveChangesAsync(Token));
        Assert.Equal(2, await winner.Reactions.CountAsync(Token));
        Assert.Equal(2, await winner.Set<DbEvent>().CountAsync(Token));
    }

    [Theory]
    [InlineData("sqlite", false)]
    [InlineData("postgres", false)]
    [InlineData("sqlserver", false)]
    [InlineData("sqlite", true)]
    [InlineData("postgres", true)]
    [InlineData("sqlserver", true)]
    public async Task Unrelated_inline_key_collision_propagates_the_database_error(
        string provider, bool existingStream)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        if (provider == "sqlite") await connection.OpenAsync(Token);
        await using var services = CreateServices(provider, connection, new BeforeSave());
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Orders>();
        await db.Database.EnsureCreatedAsync(Token);
        var id = Guid.NewGuid();
        var existing = new Reaction { Id = id };
        db.Add(existing);
        await db.SaveChangesAsync(Token);
        db.Entry(existing).State = EntityState.Detached;
        var streamId = Guid.NewGuid();
        if (existingStream)
        {
            await db.Streams.AppendAsync(streamId, ExpectedVersion.NoStream, [new Processed("seed")], Token);
        }
        var unrelated = new Reaction();
        db.Add(unrelated);
        var op = new AppendOperation(streamId, existingStream ? ExpectedVersion.Exact(1) : ExpectedVersion.NoStream,
            [new Processed("review", true).WithEventId(id)]);

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.Streams.AppendAsync(op, Token));

        Assert.Contains(error.Entries, e => e.Entity is Reaction);
        Assert.Equal(EntityState.Added, db.Entry(unrelated).State);
        Assert.Equal(1, await db.SaveChangesAsync(Token));
        Assert.False(await db.Set<DbEvent>().AnyAsync(e => e.EventId == id, Token));
    }

    [Fact]
    public async Task Sqlite_not_null_failure_is_not_hidden_by_a_concurrent_commit()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Token);
        var beforeSave = new BeforeSave();
        await using var services = CreateServices("sqlite", connection, beforeSave);
        await using var first = services.CreateAsyncScope();
        await using var second = services.CreateAsyncScope();
        var winner = first.ServiceProvider.GetRequiredService<Orders>();
        var retry = second.ServiceProvider.GetRequiredService<Orders>();
        await winner.Database.EnsureCreatedAsync(Token);

        var op = new AppendOperation(Guid.NewGuid(), ExpectedVersion.NoStream,
            [new Processed("review").WithEventId(Guid.NewGuid())]);
        beforeSave.Once = () => winner.Streams.AppendAsync(op, Token);
        second.ServiceProvider.GetRequiredService<Handler>().OnHandle = () =>
            retry.Add(new Reaction { Value = null! });

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => retry.Streams.AppendAsync(op, Token));
        Assert.Equal(1299, Assert.IsType<SqliteException>(error.InnerException).SqliteExtendedErrorCode);
    }

    [Theory]
    [InlineData("retry", false)]
    [InlineData("retry", true)]
    [InlineData("different-id", false)]
    [InlineData("different-payload", false)]
    [InlineData("different-payload", true)]
    public async Task Losing_append_reverts_handler_edits_and_preserves_caller_changes(
        string scenario, bool keyByEventId)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var beforeSave = new BeforeSave();
        await using var services = CreateServices("sqlite", connection, beforeSave);
        await using var first = services.CreateAsyncScope();
        await using var second = services.CreateAsyncScope();
        var winner = first.ServiceProvider.GetRequiredService<Orders>();
        var retry = second.ServiceProvider.GetRequiredService<Orders>();
        await connection.OpenAsync(Token);
        await retry.Database.EnsureCreatedAsync(Token);

        var edited = new Reaction();
        var removed = new Reaction();
        var callerEdit = new Reaction();
        var callerDelete = new Reaction();
        retry.AddRange(edited, removed, callerEdit, callerDelete);
        await retry.SaveChangesAsync(Token);
        callerEdit.Value = "pending";
        retry.Remove(callerDelete);
        second.ServiceProvider.GetRequiredService<Handler>().OnHandle = () =>
        {
            edited.Value = "lost";
            retry.Remove(removed);
        };

        var id = Guid.NewGuid();
        var streamId = Guid.NewGuid();
        var op = new AppendOperation(streamId, ExpectedVersion.NoStream,
            [new Processed("review", keyByEventId).WithEventId(id)]);
        var competitor = new AppendOperation(streamId, ExpectedVersion.NoStream,
            [new Processed(scenario == "different-payload" ? "other" : "review", keyByEventId)
                .WithEventId(scenario == "different-id" ? Guid.NewGuid() : id)]);
        beforeSave.Once = () => winner.Streams.AppendAsync(op, Token);
        Task<AppendResult> Append() => retry.Streams.AppendAsync(competitor, Token);
        if (scenario == "different-id")
            await Assert.ThrowsAsync<EventStoreConcurrencyException>(Append);
        else if (scenario == "different-payload")
            await Assert.ThrowsAsync<EventStoreIdempotencyConflictException>(Append);
        else
            Assert.True((await Append()).WasAlreadyCommitted);

        Assert.Equal("original", edited.Value);
        Assert.Equal(EntityState.Unchanged, retry.Entry(removed).State);
        Assert.Equal(EntityState.Modified, retry.Entry(callerEdit).State);
        Assert.Equal(EntityState.Deleted, retry.Entry(callerDelete).State);
        await retry.SaveChangesAsync(Token);

        var rows = await winner.Reactions.AsNoTracking().ToListAsync(Token);
        Assert.Single(rows, r => r.EventId != Guid.Empty);
        Assert.Contains(rows, r => r.Id == callerEdit.Id && r.Value == "pending");
        Assert.DoesNotContain(rows, r => r.Id == callerDelete.Id);
        Assert.Contains(rows, r => r.Id == edited.Id && r.Value == "original");
        Assert.Contains(rows, r => r.Id == removed.Id);
    }

    private ServiceProvider CreateServices(
        string provider, SqliteConnection connection, BeforeSave beforeSave, int? maxBatchSize = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<Orders>(options =>
        {
            switch (provider)
            {
                case "sqlite": options.UseSqlite(connection); break;
                case "postgres":
                    options.UseNpgsql(postgres.ConnectionString, o =>
                    {
                        if (maxBatchSize is int size) o.MaxBatchSize(size);
                    });
                    break;
                case "sqlserver":
                    options.UseSqlServer(sqlServer.ConnectionString, o =>
                    {
                        if (maxBatchSize is int size) o.MaxBatchSize(size);
                    });
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(provider));
            }
            options.AddInterceptors(beforeSave);
        });
        services.AddEventStore(b => b.ExistingDbContext<Orders>());
        services.AddInlineEventHandlers<Orders>(h => h.Add<Handler, Processed>());
        return services.BuildServiceProvider();
    }

    private sealed class BeforeSave : SaveChangesInterceptor
    {
        internal Func<Task<AppendResult>>? Once { get; set; }
        internal AppendResult? Committed { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Once is { } commit)
            {
                Once = null;
                Committed = await commit();
            }
            return result;
        }
    }

    private sealed class Orders(DbContextOptions<Orders> options) : DbContext(options)
    {
        internal DbSet<Reaction> Reactions => Set<Reaction>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            if (Database.IsSqlite()) Sqlite.ModelBuilderExtensions.UseEventStore(builder);
            else if (Database.IsNpgsql()) Postgres.ModelBuilderExtensions.UseEventStore(builder);
            else SqlServer.ModelBuilderExtensions.UseEventStore(builder);
            // EF orders independent inserts by table name. Make the reaction fail before the stream.
            builder.Entity<Reaction>().ToTable("ApprovalReceipts");
        }
    }

    private sealed class Reaction
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid EventId { get; set; }
        public string Value { get; set; } = "original";
    }

    private sealed record Processed(string Value, bool KeyByEventId = false);

    private sealed class Handler(Orders db) : IInlineEventHandler<Processed>
    {
        internal int Calls { get; private set; }
        internal Action? OnHandle { get; set; }

        public Task Handle(IEventEnvelope<Processed> envelope, CancellationToken ct)
        {
            Calls++;
            db.Add(new Reaction
            {
                Id = envelope.Data.KeyByEventId ? envelope.Id : Guid.NewGuid(),
                EventId = envelope.Id
            });
            OnHandle?.Invoke();
            return Task.CompletedTask;
        }
    }
}
