using EventStoreCore.Abstractions;
using System.Collections.Concurrent;

namespace EventStoreCore;

/// <summary>
/// Provides dependency-free daemon liveness and fault health checks.
/// </summary>
public sealed class DaemonHealthMonitor
{
    private readonly record struct HealthKey(Type Context, string Kind, string Identity, CheckpointScopeKey Scope);

    private readonly ConcurrentDictionary<HealthKey, DaemonHealthEntry> _entries = new();
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates a daemon health monitor.</summary>
    /// <param name="timeProvider">Optional clock used to evaluate staleness.</param>
    public DaemonHealthMonitor(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Evaluates all observed daemons. A faulted checkpoint is unhealthy; an overdue heartbeat is degraded.
    /// </summary>
    /// <param name="stalledAfter">Maximum age of a healthy heartbeat.</param>
    /// <returns>The current daemon health report.</returns>
    public DaemonHealthReport CheckHealth(TimeSpan stalledAfter)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(stalledAfter, TimeSpan.Zero);
        var now = _timeProvider.GetUtcNow();
        var entries = _entries.Values
            .OrderBy(entry => entry.Identity, StringComparer.Ordinal)
            .ThenBy(entry => entry.DaemonKind, StringComparer.Ordinal)
            .ThenBy(entry => entry.DbContextName, StringComparer.Ordinal)
            .ThenBy(entry => entry.TenantId)
            .ToArray();
        var status = entries.Any(entry => entry.IsFaulted)
            ? DaemonHealthStatus.Unhealthy
            : entries.Any(entry => now - entry.LastHeartbeat > stalledAfter)
                ? DaemonHealthStatus.Degraded
                : DaemonHealthStatus.Healthy;
        return new DaemonHealthReport(status, entries);
    }

    internal void Observe<TDbContext>(
        string identity, string kind, CheckpointScopeKey scope, SubscriptionState state)
    {
        if (state is SubscriptionState.DeadLettered or SubscriptionState.Faulted)
        {
            // Persisted LastError can contain a stack trace. Only expose the state on restart.
            Fault<TDbContext>(identity, kind, scope, state.ToString());
        }
        else
        {
            Heartbeat<TDbContext>(identity, kind, scope);
        }
    }

    internal void Heartbeat<TDbContext>(string identity, string kind, CheckpointScopeKey scope) =>
        Record(new HealthKey(typeof(TDbContext), kind, identity, scope), false, null);

    internal void Fault<TDbContext>(string identity, string kind, CheckpointScopeKey scope, string? error) =>
        Record(new HealthKey(typeof(TDbContext), kind, identity, scope), true, error);

    private void Record(HealthKey key, bool faulted, string? error)
    {
        _entries[key] = new DaemonHealthEntry(key.Identity, key.Kind, _timeProvider.GetUtcNow(), faulted, error)
        {
            DbContextName = key.Context.FullName ?? key.Context.Name,
            TenantId = key.Scope.IsTenant ? key.Scope.TenantId : null
        };
    }
}

/// <summary>Overall daemon health state.</summary>
public enum DaemonHealthStatus
{
    /// <summary>All observed daemons are live and non-faulted.</summary>
    Healthy,
    /// <summary>At least one daemon heartbeat is overdue.</summary>
    Degraded,
    /// <summary>At least one checkpoint is faulted or dead-lettered.</summary>
    Unhealthy
}

/// <summary>
/// Represents current health for all observed daemons.
/// </summary>
/// <param name="Status">The overall health status.</param>
/// <param name="Entries">Per-daemon health details.</param>
public sealed record DaemonHealthReport(
    DaemonHealthStatus Status,
    IReadOnlyList<DaemonHealthEntry> Entries);

/// <summary>
/// Represents liveness and fault information for one logical daemon identity.
/// </summary>
/// <param name="Identity">The stable logical identity.</param>
/// <param name="DaemonKind">The daemon kind.</param>
/// <param name="LastHeartbeat">The latest observed heartbeat or fault.</param>
/// <param name="IsFaulted">Whether the latest observed transition was a fault.</param>
/// <param name="LastError">The latest fault message.</param>
public sealed record DaemonHealthEntry(
    string Identity,
    string DaemonKind,
    DateTimeOffset LastHeartbeat,
    bool IsFaulted,
    string? LastError)
{
    /// <summary>Full name of the owning context type, when known.</summary>
    public string? DbContextName { get; init; }

    /// <summary>Tenant checkpoint identifier, or null for a global checkpoint.</summary>
    public Guid? TenantId { get; init; }
}
