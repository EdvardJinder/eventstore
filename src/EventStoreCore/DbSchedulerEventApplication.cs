namespace EventStoreCore;

internal sealed class DbSchedulerEventApplication
{
    public string ProviderName { get; set; } = null!;

    public string RegistrationName { get; set; } = null!;

    // Mapped together by providers that need lengths to distinguish padded names.
    internal int ProviderNameLength { get; private set; }

    internal int RegistrationNameLength { get; private set; }

    public Guid TenantId { get; set; }

    public Guid EventId { get; set; }

    public Guid ClaimId { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? CompletedAtUtc { get; set; }
}
