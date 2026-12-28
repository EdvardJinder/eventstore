using EventStoreCore.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EventStoreCore;

internal sealed class EfCoreSchedulerEventApplicationStore<TDbContext>(
    IServiceScopeFactory scopeFactory,
    IOptions<SchedulerOptions> options)
    : ISchedulerEventApplicationStore
    where TDbContext : DbContext
{
    public async Task<SchedulerClaimResult> TryClaimAsync(
        string providerName,
        string registrationName,
        Guid tenantId,
        Guid eventId,
        Guid claimId,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();

        var application = FindApplication(dbContext, providerName, registrationName, tenantId, eventId);
        var existing = await application.AsNoTracking().SingleOrDefaultAsync(ct);
        if (existing is { CompletedAtUtc: not null })
        {
            return SchedulerClaimResult.Completed;
        }

        var now = DateTime.UtcNow;
        var cutoff = now - options.Value.ClaimTimeout;
        if (existing is { CreatedAtUtc: var createdAtUtc } && createdAtUtc > cutoff)
        {
            return SchedulerClaimResult.Busy;
        }

        if (existing is not null)
        {
            var recovered = await application
                .Where(x => x.CompletedAtUtc == null && x.CreatedAtUtc <= cutoff)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(x => x.ClaimId, claimId)
                    .SetProperty(x => x.CreatedAtUtc, now),
                    ct);

            // Losing a takeover race does not prove that the winning worker finished.
            return recovered == 1 ? SchedulerClaimResult.Acquired : SchedulerClaimResult.Busy;
        }

        dbContext.Add(new DbSchedulerEventApplication
        {
            ProviderName = providerName,
            RegistrationName = registrationName,
            TenantId = tenantId,
            EventId = eventId,
            ClaimId = claimId,
            CreatedAtUtc = now
        });

        try
        {
            await dbContext.SaveChangesAsync(ct);
            return SchedulerClaimResult.Acquired;
        }
        catch (DbUpdateException)
        {
            var winner = await application.AsNoTracking().SingleOrDefaultAsync(ct);
            if (winner is null)
            {
                throw;
            }

            return winner.CompletedAtUtc is null ? SchedulerClaimResult.Busy : SchedulerClaimResult.Completed;
        }
    }

    public async Task<bool> TryCompleteAsync(
        string providerName,
        string registrationName,
        Guid tenantId,
        Guid eventId,
        Guid claimId,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();

        // Compare ownership in the write itself. A timed-out worker may return after takeover.
        var now = DateTime.UtcNow;
        var updated = await FindApplication(dbContext, providerName, registrationName, tenantId, eventId)
            .Where(x => x.ClaimId == claimId && x.CompletedAtUtc == null)
            .ExecuteUpdateAsync(updates => updates.SetProperty(x => x.CompletedAtUtc, now), ct);
        return updated == 1;
    }

    public async Task AbandonAsync(
        string providerName,
        string registrationName,
        Guid tenantId,
        Guid eventId,
        Guid claimId,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();

        await FindApplication(dbContext, providerName, registrationName, tenantId, eventId)
            .Where(x => x.ClaimId == claimId && x.CompletedAtUtc == null)
            .ExecuteDeleteAsync(ct);
    }

    private static IQueryable<DbSchedulerEventApplication> FindApplication(
        TDbContext dbContext, string providerName, string registrationName, Guid tenantId, Guid eventId)
    {
        var applications = dbContext.Set<DbSchedulerEventApplication>();
        var query = applications
            .Where(x => x.ProviderName == providerName &&
                        x.RegistrationName == registrationName &&
                        x.TenantId == tenantId &&
                        x.EventId == eventId);

        var entity = applications.EntityType;
        if (entity.FindProperty(nameof(DbSchedulerEventApplication.RegistrationNameLength)) is null)
        {
            return query;
        }

        // A provider that pads comparisons can also silently truncate excess spaces on insert.
        ValidateLength(nameof(DbSchedulerEventApplication.ProviderName), providerName, nameof(providerName));
        ValidateLength(nameof(DbSchedulerEventApplication.RegistrationName), registrationName, nameof(registrationName));
        return query.Where(x => x.ProviderNameLength == providerName.Length &&
                                x.RegistrationNameLength == registrationName.Length);

        void ValidateLength(string property, string value, string parameter)
        {
            if (entity.GetProperty(property).GetMaxLength() is int limit)
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, limit, parameter);
            }
        }
    }
}
