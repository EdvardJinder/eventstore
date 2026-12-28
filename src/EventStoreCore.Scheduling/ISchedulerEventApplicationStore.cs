namespace EventStoreCore.Scheduling;

internal enum SchedulerClaimResult
{
    Busy,
    Acquired,
    Completed
}

internal interface ISchedulerEventApplicationStore
{
    Task<SchedulerClaimResult> TryClaimAsync(
        string providerName,
        string registrationName,
        Guid tenantId,
        Guid eventId,
        Guid claimId,
        CancellationToken ct);

    Task<bool> TryCompleteAsync(
        string providerName,
        string registrationName,
        Guid tenantId,
        Guid eventId,
        Guid claimId,
        CancellationToken ct);

    Task AbandonAsync(
        string providerName,
        string registrationName,
        Guid tenantId,
        Guid eventId,
        Guid claimId,
        CancellationToken ct);
}
