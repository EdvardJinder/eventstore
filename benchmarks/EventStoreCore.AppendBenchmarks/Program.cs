using System.Diagnostics;
using EventStoreCore;
using EventStoreCore.Abstractions;
using EventStoreCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

await using var postgres = new PostgreSqlBuilder("postgres:17").Build();
await postgres.StartAsync();
var options = new DbContextOptionsBuilder<BenchmarkContext>()
    .UseNpgsql(postgres.GetConnectionString())
    .Options;
await using var setup = new BenchmarkContext(options);
await setup.Database.EnsureCreatedAsync();

// Warm up the same query and write paths outside the measured streams.
var warmup = await SeedAsync(10);
for (var i = 0; i < 5; i++)
{
    await MeasureAsync(warmup, 10 + i);
}

Console.WriteLine("Initial events | Median ms | Median allocated KiB | Tracked entries (first sample)");
foreach (var size in new[] { 100, 10_000, 100_000 })
{
    var id = await SeedAsync(size);
    var samples = new (double Ms, long Bytes, int Tracked)[5];
    for (var i = 0; i < samples.Length; i++)
    {
        samples[i] = await MeasureAsync(id, size + i);
    }

    var median = samples.Length / 2;
    var ms = samples.OrderBy(s => s.Ms).ElementAt(median).Ms;
    var kib = samples.OrderBy(s => s.Bytes).ElementAt(median).Bytes / 1024.0;
    Console.WriteLine(FormattableString.Invariant(
        $"{size} | {ms:F2} | {kib:F1} | {samples[0].Tracked}"));
}

async Task<(double Ms, long Bytes, int Tracked)> MeasureAsync(Guid streamId, int version)
{
    await using var db = new BenchmarkContext(options);
    var operation = new AppendOperation(streamId, ExpectedVersion.Exact(version),
        [new Deposit(1).WithEventId(Guid.NewGuid())]);
    var store = db.Streams;
    var allocated = GC.GetTotalAllocatedBytes(precise: true);
    var start = Stopwatch.GetTimestamp();
    var result = await store.AppendAsync(operation);
    var elapsed = Stopwatch.GetElapsedTime(start);
    var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
    if (result.WasAlreadyCommitted || result.CurrentVersion != version + 1 || result.Events.Count != 1)
    {
        throw new InvalidOperationException("The measured append did not commit exactly one event.");
    }

    return (elapsed.TotalMilliseconds, bytes, db.ChangeTracker.Entries().Count());
}

async Task<Guid> SeedAsync(int size)
{
    // Generate valid history on the server so setup never tracks the historical events.
    var id = Guid.NewGuid();
    var type = typeof(Deposit).AssemblyQualifiedName!;
    var json = System.Text.Json.JsonSerializer.Serialize(new Deposit(1));
    await setup.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO "Streams" ("Id", "StreamType", "TenantId", "CurrentVersion", "CreatedTimestamp", "UpdatedTimestamp")
        VALUES ({id}, '', {Guid.Empty}, {size}, now(), now());

        INSERT INTO "Events" ("StreamId", "StreamType", "TenantId", "Version", "EventId", "Type", "TypeName", "Data", "Timestamp")
        SELECT {id}, '', {Guid.Empty}, v, gen_random_uuid(), {type}, 'deposit', {json}::jsonb, now()
        FROM generate_series(1, {size}) v;
        """);
    return id;
}

internal sealed record Deposit(int Amount);

internal sealed class BenchmarkContext(DbContextOptions<BenchmarkContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder builder) => builder.UseEventStore();
}
