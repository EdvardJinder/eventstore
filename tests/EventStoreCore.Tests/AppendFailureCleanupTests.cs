using EventStoreCore.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EventStoreCore.Tests;

public sealed class AppendFailureCleanupTests(PostgresFixture postgres, SqlServerFixture sqlServer)
    : IClassFixture<PostgresFixture>, IClassFixture<SqlServerFixture>
{
    [Theory]
    [InlineData("sqlite", "serialize", true)]
    [InlineData("sqlite", "serialize", false)]
    [InlineData("sqlite", "cancel", true)]
    [InlineData("sqlite", "cancel", false)]
    [InlineData("sqlite", "database", true)]
    [InlineData("sqlite", "snapshot", true)]
    [InlineData("sqlite", "saved", true)]
    [InlineData("postgres", "serialize", true)]
    [InlineData("postgres", "cancel", true)]
    [InlineData("sqlserver", "serialize", true)]
    [InlineData("sqlserver", "cancel", true)]
    public async Task Later_save_does_not_commit_a_failed_batch(string provider, string failure, bool existing)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        if (provider == "sqlite") await connection.OpenAsync(ct);
        await using var services = new ServiceCollection()
            .AddDbContext<Store>(o =>
            {
                if (provider == "sqlite") o.UseSqlite(connection);
                else if (provider == "postgres") o.UseNpgsql(postgres.ConnectionString);
                else o.UseSqlServer(sqlServer.ConnectionString);
            })
            .AddEventStore(b =>
            {
                b.ExistingDbContext<Store>();
                b.UseSnapshots(s => s.For<Counter>("count", o => o.Interval = 1));
            })
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        await db.Database.EnsureCreatedAsync(ct);
        var id = Guid.NewGuid();
        var before = existing ? 1 : 0;
        if (existing)
            await db.Streams.AppendAsync("count", id, ExpectedVersion.NoStream, [new Work(1)], ct);

        var edit = new Note();
        var deleted = new Note();
        db.AddRange(edit, deleted);
        await db.SaveChangesAsync(ct);
        edit.Text = "pending";
        db.Remove(deleted);
        var added = new Note();
        db.Add(added);
        var afterSave = new Note();

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        void Saving(object? sender, SavingChangesEventArgs args)
        {
            if (failure == "cancel") cancel.Cancel();
            if (failure == "database") db.Add(new Note { Text = null! });
        }
        void Saved(object? sender, SavedChangesEventArgs args)
        {
            if (failure != "saved") return;
            db.Add(afterSave);
            throw new InvalidOperationException("after commit");
        }
        db.SavingChanges += Saving;
        db.SavedChanges += Saved;

        var expected = existing ? ExpectedVersion.Exact(1) : ExpectedVersion.NoStream;
        var valid = new AppendOperation(id, expected,
            [new Work(2).WithEventId(Guid.NewGuid()), new Work(3).WithEventId(Guid.NewGuid())]) { StreamType = "count" };
        var attempt = failure switch
        {
            "serialize" => new AppendOperation(id, expected, [new Work(2), new Invalid(double.NaN)]) { StreamType = "count" },
            "snapshot" => new AppendOperation(id, expected, [new Work(2), new Work(-1)]) { StreamType = "count" },
            _ => valid
        };
        var error = await Record.ExceptionAsync(() => db.Streams.AppendAsync(attempt, cancel.Token));
        db.SavingChanges -= Saving;
        db.SavedChanges -= Saved;
        switch (failure)
        {
            case "serialize": Assert.IsType<ArgumentException>(error); break;
            case "cancel": Assert.IsAssignableFrom<OperationCanceledException>(error); break;
            case "database": Assert.IsType<DbUpdateException>(error); break;
            case "saved": Assert.Equal("after commit", error?.Message); break;
            default: Assert.Equal("negative work", error?.Message); break;
        }

        Assert.Equal(EntityState.Added, db.Entry(added).State);
        Assert.Equal(EntityState.Modified, db.Entry(edit).State);
        Assert.Equal(EntityState.Deleted, db.Entry(deleted).State);
        Assert.Equal("original", db.Entry(edit).Property(x => x.Text).OriginalValue);
        Assert.Equal("pending", edit.Text);
        var committed = failure == "saved";
        if (committed) Assert.Equal(EntityState.Added, db.Entry(afterSave).State);
        Assert.Equal(committed ? 4 : 3, await db.SaveChangesAsync(ct));

        await using var read = services.CreateAsyncScope();
        var fresh = read.ServiceProvider.GetRequiredService<Store>();
        var stored = await fresh.Streams.FetchForReadingAsync("count", id, ct);
        var count = committed ? before + 2 : before;
        Assert.Equal(count, stored?.Version ?? 0);
        Assert.Equal(count, stored?.Events.Count ?? 0);
        Assert.Equal(count, await fresh.Set<DbSnapshot>().Where(x => x.StreamId == id)
            .Select(x => x.Version).SingleOrDefaultAsync(ct));

        var retry = await db.Streams.AppendAsync(valid, ct);
        Assert.Equal(committed, retry.WasAlreadyCommitted);
        var result = await fresh.Streams.FetchForReadingAsync("count", id, ct);
        Assert.Equal(Enumerable.Range(1, before + 2).Select(i => (long)i), result!.Events.Select(e => e.Version));
        Assert.Equal(before + 5, (await fresh.Streams.FetchForReadingAsync<Counter>("count", id, ct))!.State.Value);
    }

    private sealed record Work(int Value);
    private sealed record Invalid(double Value);

    private sealed class Counter : IState
    {
        public int Value { get; set; }
        public void Apply(IEvent e)
        {
            var value = ((Work)e.Data).Value;
            if (value < 0) throw new InvalidOperationException("negative work");
            Value += value;
        }
    }

    private sealed class Note
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Text { get; set; } = "original";
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            if (Database.IsSqlite()) Sqlite.ModelBuilderExtensions.UseEventStore(builder);
            else if (Database.IsNpgsql()) Postgres.ModelBuilderExtensions.UseEventStore(builder);
            else SqlServer.ModelBuilderExtensions.UseEventStore(builder);
            builder.Entity<Note>();
        }
    }
}
