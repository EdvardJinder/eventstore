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
    [InlineData("sqlite")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task Recovered_append_does_not_save_a_second_reaction_on_the_next_save(string provider)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var beforeSave = new BeforeSave();
        await using var services = CreateServices(provider, connection, beforeSave);
        await using var first = services.CreateAsyncScope();
        await using var second = services.CreateAsyncScope();
        var winner = first.ServiceProvider.GetRequiredService<Orders>();
        var retry = second.ServiceProvider.GetRequiredService<Orders>();
        if (provider == "sqlite") await connection.OpenAsync(Token);
        await winner.Database.EnsureCreatedAsync(Token);

        var eventId = Guid.NewGuid();
        var op = new AppendOperation(Guid.NewGuid(), ExpectedVersion.NoStream,
            [new Processed("review").WithEventId(eventId)]);
        var unrelated = new Reaction();
        retry.Add(unrelated);

        // Both readers have missed the event. Commit the winner before the other context writes.
        beforeSave.Once = () => winner.Streams.AppendAsync(op, Token);
        var recovered = await retry.Streams.AppendAsync(op, Token);

        Assert.True(recovered.WasAlreadyCommitted);
        Assert.Equal(beforeSave.Committed!.Events, recovered.Events);
        Assert.Equal(1, second.ServiceProvider.GetRequiredService<Handler>().Calls);
        Assert.Equal(EntityState.Added, retry.Entry(unrelated).State);
        Assert.Equal(1, await winner.Reactions.CountAsync(x => x.EventId == eventId, Token));
        await retry.SaveChangesAsync(Token);

        Assert.Equal(1, await winner.Reactions.CountAsync(x => x.EventId == eventId, Token));
        Assert.True(await winner.Reactions.AnyAsync(x => x.Id == unrelated.Id, Token));
        Assert.Equal(1, await winner.Set<DbEvent>().CountAsync(x => x.EventId == eventId, Token));
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("different-id")]
    [InlineData("different-payload")]
    public async Task Losing_append_reverts_handler_edits_and_preserves_caller_changes(string scenario)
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
            [new Processed("review").WithEventId(id)]);
        var competitor = new AppendOperation(streamId, ExpectedVersion.NoStream,
            [new Processed(scenario == "different-payload" ? "other" : "review")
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

    private ServiceProvider CreateServices(string provider, SqliteConnection connection, BeforeSave beforeSave)
    {
        var services = new ServiceCollection();
        services.AddDbContext<Orders>(options =>
        {
            switch (provider)
            {
                case "sqlite": options.UseSqlite(connection); break;
                case "postgres": options.UseNpgsql(postgres.ConnectionString); break;
                case "sqlserver": options.UseSqlServer(sqlServer.ConnectionString); break;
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
            builder.Entity<Reaction>();
        }
    }

    private sealed class Reaction
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid EventId { get; set; }
        public string Value { get; set; } = "original";
    }

    private sealed record Processed(string Value);

    private sealed class Handler(Orders db) : IInlineEventHandler<Processed>
    {
        internal int Calls { get; private set; }
        internal Action? OnHandle { get; set; }

        public Task Handle(IEventEnvelope<Processed> envelope, CancellationToken ct)
        {
            Calls++;
            db.Add(new Reaction { EventId = envelope.Id });
            OnHandle?.Invoke();
            return Task.CompletedTask;
        }
    }
}
