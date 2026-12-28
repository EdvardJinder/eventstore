using EventStoreCore.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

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
    [InlineData("overflow", false)]
    [InlineData("overflow", true)]
    public async Task SqlServer_scheduler_preserves_distinct_names_and_replay_identity(
        string scenario, bool fromBeta)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = new ServiceCollection()
            .AddOptions()
            .AddDbContext<CurrentSqlServerContext>(o => o.UseSqlServer(_sqlServerFixture.ConnectionString))
            .AddEventStore(builder => builder.ExistingDbContext<CurrentSqlServerContext>())
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CurrentSqlServerContext>();
        await db.Database.EnsureDeletedAsync(ct);
        await db.GetService<IRelationalDatabaseCreator>().CreateAsync(ct);

        var tenantId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var completed = NewClaim("pay", completed: true);
        var pending = NewClaim("pending", completed: false);
        IModel? source = null;
        if (fromBeta)
        {
            var options = new DbContextOptionsBuilder().UseSqlServer(_sqlServerFixture.ConnectionString).Options;
            await using var beta = new BetaSqlServerContext(options);
            source = beta.GetService<IDesignTimeModel>().Model;
            await ApplyGeneratedMigrationAsync(beta, null, source, ct);
            beta.AddRange(completed, pending);
            await beta.SaveChangesAsync(ct);
        }

        await ApplyGeneratedMigrationAsync(db, source, db.GetService<IDesignTimeModel>().Model, ct);
        var applications = db.Set<DbSchedulerEventApplication>().AsNoTracking();
        var store = services.GetRequiredService<ISchedulerEventApplicationStore>();
        if (fromBeta)
        {
            var history = await applications.ToArrayAsync(ct);
            Assert.Equal(2, history.Length);
            foreach (var old in new[] { completed, pending })
            {
                var saved = Assert.Single(history, x => x.RegistrationName == old.RegistrationName);
                Assert.Equal(old.ProviderName, saved.ProviderName);
                Assert.Equal(old.TenantId, saved.TenantId);
                Assert.Equal(old.EventId, saved.EventId);
                Assert.Equal(old.ClaimId, saved.ClaimId);
                Assert.Equal(old.CreatedAtUtc, saved.CreatedAtUtc);
                Assert.Equal(old.CompletedAtUtc, saved.CompletedAtUtc);
            }
            Assert.Equal(SchedulerClaimResult.Busy, await Claim("Hangfire", "pending", Guid.NewGuid()));
        }
        else
        {
            await Apply("Hangfire", "pay");
        }

        switch (scenario)
        {
            case "case":
                await Apply("Hangfire", "PAY");
                await Apply("Hangfire", "Pay");
                await Apply("hangfire", "pay");
                break;
            case "spaces":
                await Apply("Hangfire", "pay ");
                await Apply("Hangfire", "pay  ");
                await Apply("Hangfire ", "pay");

                // Even with the same owner, writes must target the exact name.
                var owner = Guid.NewGuid();
                Assert.Equal(SchedulerClaimResult.Acquired, await Claim("Hangfire", "send ", owner));
                Assert.False(await store.TryCompleteAsync("Hangfire", "send", tenantId, eventId, owner, ct));
                await store.AbandonAsync("Hangfire", "send", tenantId, eventId, owner, ct);
                Assert.Equal(SchedulerClaimResult.Busy, await Claim("Hangfire", "send ", Guid.NewGuid()));
                await store.AbandonAsync("Hangfire", "send ", tenantId, eventId, owner, ct);
                await Apply("Hangfire", "send ");
                break;
            case "length":
                await Apply("Hangfire", new string('a', 426));
                await Apply("Hangfire", new string('a', 427));
                var prefix = new string('界', 499);
                await Apply("Hangfire", prefix + "x");
                await Apply("Hangfire", prefix + "y");
                await Apply(new string('p', 200), prefix + "x");
                await Apply("Hangfire", string.Concat(Enumerable.Repeat("💡", 250)));
                break;
            case "overflow":
                var provider = new string('p', 200);
                var name = new string('r', 500);
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>("registrationName",
                    () => Claim(provider, name + " ", Guid.NewGuid()));
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>("providerName",
                    () => Claim(provider + " ", name, Guid.NewGuid()));
                // A truncated claim would block the valid name at the boundary.
                await Apply(provider, name);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        Assert.Equal(SchedulerClaimResult.Completed, await Claim("Hangfire", "pay", Guid.NewGuid()));
        if (fromBeta)
        {
            Assert.True(await store.TryCompleteAsync("Hangfire", "pending", tenantId, eventId, pending.ClaimId, ct));
            Assert.Equal(SchedulerClaimResult.Completed, await Claim("Hangfire", "pending", Guid.NewGuid()));
        }

        DbSchedulerEventApplication NewClaim(string name, bool completed) => new()
        {
            ProviderName = "Hangfire",
            RegistrationName = name,
            TenantId = tenantId,
            EventId = eventId,
            ClaimId = Guid.NewGuid(),
            CreatedAtUtc = DateTime.UtcNow,
            CompletedAtUtc = completed ? DateTime.UtcNow : null
        };

        Task<SchedulerClaimResult> Claim(string provider, string name, Guid owner) =>
            store.TryClaimAsync(provider, name, tenantId, eventId, owner, ct);

        async Task Apply(string provider, string name)
        {
            var owner = Guid.NewGuid();
            Assert.Equal(SchedulerClaimResult.Acquired, await Claim(provider, name, owner));
            Assert.Equal(SchedulerClaimResult.Busy, await Claim(provider, name, Guid.NewGuid()));
            Assert.True(await store.TryCompleteAsync(provider, name, tenantId, eventId, owner, ct));
            Assert.Equal(SchedulerClaimResult.Completed, await Claim(provider, name, Guid.NewGuid()));
            var saved = await applications.SingleAsync(x => x.ClaimId == owner, ct);
            Assert.Equal(provider, saved.ProviderName);
            Assert.Equal(name, saved.RegistrationName);
        }
    }
}
