using EventStoreCore.Abstractions;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EventStoreCore;


/// <summary>
/// Background service that processes async projections and handles rebuilds.
/// </summary>
/// <typeparam name="TDbContext">The DbContext type.</typeparam>
public sealed class ProjectionDaemon<TDbContext> : BackgroundService
    where TDbContext : DbContext
{
    private readonly ILogger<ProjectionDaemon<TDbContext>> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly IDistributedLockProvider _distributedLockProvider;
    private readonly ProjectionDaemonOptions _options;
    private readonly IReadOnlyList<ProjectionRegistration> _projections;
    private readonly TimeProvider _timeProvider;

    internal IReadOnlyList<ProjectionRegistration> Projections => _projections;

    /// <summary>Creates a projection daemon using the system clock.</summary>
    public ProjectionDaemon(
        ILogger<ProjectionDaemon<TDbContext>> logger,
        IServiceProvider serviceProvider,
        IDistributedLockProvider distributedLockProvider,
        IOptions<ProjectionDaemonOptions> options)
        : this(logger, serviceProvider, distributedLockProvider, options, null)
    {
    }

    /// <summary>
    /// Creates a new projection daemon.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="serviceProvider">Service provider for resolving scoped services.</param>
    /// <param name="distributedLockProvider">Distributed lock provider.</param>
    /// <param name="options">Daemon options.</param>
    /// <param name="timeProvider">Optional clock used for delays and operational timestamps.</param>
    public ProjectionDaemon(
        ILogger<ProjectionDaemon<TDbContext>> logger,
        IServiceProvider serviceProvider,
        IDistributedLockProvider distributedLockProvider,
        IOptions<ProjectionDaemonOptions> options,
        TimeProvider? timeProvider)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _distributedLockProvider = distributedLockProvider;
        _options = options.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _projections = serviceProvider.GetServices<ProjectionRegistration>()
            .Where(projection => projection.Mode == ProjectionMode.Eventual)
            .ToList();
        var duplicate = _projections
            .GroupBy(projection => projection.Name, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException(
                $"Multiple projections use the logical name '{duplicate.Key}'. Logical names must be unique.");
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException">
    /// A registered checkpoint name exceeds the provider's limit.
    /// </exception>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await CheckpointNames.ValidateAsync<TDbContext, DbProjectionStatus>(
            _serviceProvider, _projections.Select(p => p.Name));
        await base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Projection daemon starting with {Count} registered projections", _projections.Count);

        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var projection in _projections)
            {
                if (stoppingToken.IsCancellationRequested)
                    break;

                try
                {
                    await ProcessProjectionAsync(projection, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _logger.LogInformation("Projection daemon stopping gracefully");
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing projection {Projection}", projection.Name);
                    EventStoreDaemonDiagnostics.Retry(projection.Name, "projection");
                    await Task.Delay(_options.RetryDelay, _timeProvider, stoppingToken);
                }
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(_options.PollingInterval, _timeProvider, stoppingToken);
            }
        }
    }


    /// <summary>
    /// Processes a single projection, including rebuild logic.
    /// </summary>
    /// <param name="projection">The projection registration.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task ProcessProjectionAsync(ProjectionRegistration projection, CancellationToken ct)
    {
        var checkpointScopes = await GetCheckpointScopesAsync(projection.Name, ct);

        foreach (var checkpointScope in checkpointScopes)
        {
            try
            {
                await ProcessProjectionScopeAsync(projection, checkpointScope, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (checkpointScope.IsTenant)
            {
                _logger.LogError(
                    ex,
                    "Error processing projection {Projection} in tenant checkpoint scope {TenantId}",
                    projection.Name,
                    checkpointScope.TenantId);
            }
        }
    }

    private async Task ProcessProjectionScopeAsync(
        ProjectionRegistration projection,
        CheckpointScopeKey checkpointScope,
        CancellationToken ct)
    {
        var lockName = $"projection:{projection.Name}{checkpointScope.LockSuffix}";

        IDistributedSynchronizationHandle? lockHandle = null;
        try
        {
            lockHandle = await _distributedLockProvider.TryAcquireLockAsync(
                lockName,
                ValidateLockTimeout(_options.LockTimeout),
                ct);

            if (lockHandle == null)
            {
                EventStoreDaemonDiagnostics.LockContended(projection.Name, "projection");
                _logger.LogDebug("Could not acquire lock for projection {Projection}, another instance may be processing", projection.Name);
                return;
            }

            _logger.LogDebug("Acquired lock for projection {Projection}", projection.Name);

            using var scope = _serviceProvider.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();

            var status = await GetOrCreateStatusAsync(dbContext, projection, checkpointScope, ct);

            // Check for version mismatch and trigger rebuild if configured
            if (_options.AutoRebuildOnVersionChange && status.Version != projection.Version)
            {
                if (checkpointScope.IsTenant)
                {
                    throw new InvalidOperationException(
                        "Tenant-scoped projection checkpoints do not support automatic rebuild because projection ClearAsync is not tenant-aware. " +
                        "Disable AutoRebuildOnVersionChange or run a global projection rebuild.");
                }

                _logger.LogInformation(
                    "Projection {Projection} version changed from {OldVersion} to {NewVersion}, triggering rebuild",
                    projection.Name, status.Version, projection.Version);

                await InitiateRebuildAsync(dbContext, scope.ServiceProvider, projection, status, ct);
            }

            // Process based on current state
            switch (status.State)
            {
                case ProjectionState.Active:
                    await ProcessEventsAsync(dbContext, scope.ServiceProvider, projection, status, ct);
                    break;

                case ProjectionState.Rebuilding:
                    await ContinueRebuildAsync(dbContext, scope.ServiceProvider, projection, status, ct);
                    break;

                case ProjectionState.Paused:
                    _serviceProvider.GetService<DaemonHealthMonitor>()?
                        .Heartbeat<TDbContext>(projection.Name, "projection", checkpointScope);
                    _logger.LogDebug("Projection {Projection} is paused, skipping", projection.Name);
                    break;

                case ProjectionState.Faulted:
                    _serviceProvider.GetService<DaemonHealthMonitor>()?
                        .Fault<TDbContext>(projection.Name, "projection", checkpointScope, status.State.ToString());
                    _logger.LogDebug("Projection {Projection} is faulted, requires manual intervention", projection.Name);
                    break;
            }
        }
        finally
        {
            if (lockHandle != null)
            {
                await lockHandle.DisposeAsync();
                _logger.LogDebug("Released lock for projection {Projection}", projection.Name);
            }
        }
    }

    private static TimeSpan ValidateLockTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new InvalidOperationException(
                $"{nameof(ProjectionDaemonOptions.LockTimeout)} must be non-negative or Timeout.InfiniteTimeSpan.");
        }

        return timeout;
    }

    /// <summary>
    /// Gets or creates the projection status record.
    /// </summary>
    /// <param name="dbContext">The DbContext used for persistence.</param>
    /// <param name="projection">The projection registration.</param>
    /// <param name="checkpointScope">The global or tenant checkpoint scope.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The projection status record.</returns>
    private async Task<DbProjectionStatus> GetOrCreateStatusAsync(
        TDbContext dbContext,
        ProjectionRegistration projection,
        CheckpointScopeKey checkpointScope,
        CancellationToken ct)
    {
        var status = await dbContext.Set<DbProjectionStatus>()
            .WithName(projection.Name)
            .FirstOrDefaultAsync(s => s.CheckpointScope == checkpointScope.Scope && s.TenantId == checkpointScope.TenantId, ct);


        if (status == null)
        {
            status = new DbProjectionStatus
            {
                ProjectionName = projection.Name,
                CheckpointScope = checkpointScope.Scope,
                TenantId = checkpointScope.TenantId,
                Version = projection.Version,
                State = ProjectionState.Active,
                Position = 0
            };
            dbContext.Set<DbProjectionStatus>().Add(status);
            await dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Created projection status for {Projection}", projection.Name);
        }

        return status;
    }

    /// <summary>
    /// Initiates a projection rebuild by clearing data and resetting status.
    /// </summary>
    /// <param name="dbContext">The DbContext used for persistence.</param>
    /// <param name="services">The application service provider for the active daemon scope.</param>
    /// <param name="projection">The projection registration.</param>
    /// <param name="status">The current projection status.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task InitiateRebuildAsync(
        TDbContext dbContext,
        IServiceProvider services,
        ProjectionRegistration projection,
        DbProjectionStatus status,
        CancellationToken ct)
    {
        _logger.LogInformation("Initiating rebuild for projection {Projection}", projection.Name);


        // Update status to rebuilding
        status.State = ProjectionState.Rebuilding;
        status.Position = 0;
        status.Version = projection.Version;
        status.RebuildStartedAt = _timeProvider.GetUtcNow();
        status.RebuildCompletedAt = null;
        status.LastError = null;
        status.FailedEventSequence = null;

        // Get total events for progress tracking
        var checkpointScope = new CheckpointScopeKey(status.CheckpointScope, status.TenantId);
        status.TotalEvents = await ApplyCheckpointScope(dbContext.Events, checkpointScope)
            .LongCountAsync(ct);

        await dbContext.SaveChangesAsync(ct);

        // Clear projection data
        _logger.LogInformation("Clearing data for projection {Projection}", projection.Name);
        await projection.ClearAction(dbContext, services, ct);
        await dbContext.SaveChangesAsync(ct);

        _logger.LogInformation("Rebuild initiated for projection {Projection}, replaying {Total} events", 
            projection.Name, status.TotalEvents);
    }

    /// <summary>
    /// Continues a rebuild by processing the next batch of events.
    /// </summary>
    /// <param name="dbContext">The DbContext used for persistence.</param>
    /// <param name="services">The application service provider for the active daemon scope.</param>
    /// <param name="projection">The projection registration.</param>
    /// <param name="status">The current projection status.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task ContinueRebuildAsync(
        TDbContext dbContext,
        IServiceProvider services,
        ProjectionRegistration projection,
        DbProjectionStatus status,
        CancellationToken ct)
    {
        var processed = await ProcessBatchAsync(dbContext, services, projection, status, ct);


        if (!processed)
        {
            // Rebuild complete
            status.State = ProjectionState.Active;
            status.RebuildCompletedAt = _timeProvider.GetUtcNow();
            await dbContext.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Rebuild completed for projection {Projection} in {Duration}",
                projection.Name,
                status.RebuildCompletedAt - status.RebuildStartedAt);
        }
    }

    /// <summary>
    /// Processes new events for an active projection.
    /// </summary>
    /// <param name="dbContext">The DbContext used for persistence.</param>
    /// <param name="services">The application service provider for the active daemon scope.</param>
    /// <param name="projection">The projection registration.</param>
    /// <param name="status">The current projection status.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task ProcessEventsAsync(
        TDbContext dbContext,
        IServiceProvider services,
        ProjectionRegistration projection,
        DbProjectionStatus status,
        CancellationToken ct)
    {
        var processed = await ProcessBatchAsync(dbContext, services, projection, status, ct);


        if (!processed)
        {
            _logger.LogDebug("Projection {Projection} is caught up at position {Position}", 
                projection.Name, status.Position);
        }
    }

    /// <summary>
    /// Processes a batch of events for a projection.
    /// </summary>
    /// <param name="dbContext">The DbContext used for persistence.</param>
    /// <param name="services">The application service provider for the active daemon scope.</param>
    /// <param name="projection">The projection registration.</param>
    /// <param name="status">The current projection status.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when events were processed; false when no events were available.</returns>
    private async Task<bool> ProcessBatchAsync(
        TDbContext dbContext,
        IServiceProvider services,
        ProjectionRegistration projection,
        DbProjectionStatus status,
        CancellationToken ct)
    {
        var checkpointScope = new CheckpointScopeKey(status.CheckpointScope, status.TenantId);
        var startedAt = _timeProvider.GetTimestamp();
        using var activity = EventStoreDaemonDiagnostics.StartBatch(projection.Name, "projection");
        var unprocessedEvents = ApplyCheckpointScope(dbContext.Events, checkpointScope)
            .Where(e => e.Sequence > status.Position);
        var headSequence = await unprocessedEvents
            .MaxAsync(e => (long?)e.Sequence, ct);

        if (!headSequence.HasValue)
        {
            _serviceProvider.GetService<DaemonHealthMonitor>()?.Heartbeat<TDbContext>(projection.Name, "projection", checkpointScope);
            return false;
        }

        var events = await projection.Options
            .ApplyPersistedFilters(unprocessedEvents)
            .Where(e => e.Sequence <= headSequence.Value)
            .OrderBy(e => e.Sequence)
            .Take(_options.BatchSize)
            .ToListAsync(ct);

        var registry = _serviceProvider.GetService<EventTypeRegistry>();
        var serializer = _serviceProvider.GetService<IEventStoreSerializer>()
            ?? new SystemTextJsonEventStoreSerializer();

        if (events.Count > 0)
        {
            _logger.LogDebug(
                "Processing batch of {Count} events for projection {Projection} starting from sequence {Sequence}",
                events.Count, projection.Name, events[0].Sequence);
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);

        try
        {
            foreach (var dbEvent in events)
            {
                var @event = dbEvent.ToEvent(registry, serializer, projection.Options.ShouldIgnoreUnknown);
                if (@event is null)
                {
                    _logger.LogDebug(
                        "Skipping unresolvable event type {TypeName} at sequence {Sequence} for projection {Projection}",
                        dbEvent.TypeName, dbEvent.Sequence, projection.Name);
                    status.Position = dbEvent.Sequence;
                    continue;
                }

                // Check if this event type is handled by the projection
                if (!projection.Options.IsHandled(@event.EventType))
                {
                    status.Position = dbEvent.Sequence;
                    continue;
                }

                // Get the key for this event
                var keySelector = projection.Options.GetKeySelector(@event.EventType);
                var key = keySelector((IEvent<object>)@event);

                // Get or create the snapshot
                var snapshot = await projection.GetOrCreateSnapshotAction(dbContext, key, ct);
                var isNew = dbContext.Entry(snapshot).State == EntityState.Detached;

                // Apply the event
                await projection.EvolveAction(dbContext, services, snapshot, @event, ct);

                // Add snapshot if it was new
                if (isNew)
                {
                    projection.AddSnapshotAction(dbContext, snapshot);
                }

                status.Position = dbEvent.Sequence;
                status.LastProcessedAt = _timeProvider.GetUtcNow();
            }

            if (events.Count < _options.BatchSize)
            {
                status.Position = headSequence.Value;
            }

            status.LastProcessedAt = _timeProvider.GetUtcNow();
            await dbContext.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            _logger.LogDebug(
                "Processed batch for projection {Projection}, new position: {Position}",
                projection.Name, status.Position);

            // Optional batch delay for throttling
            if (_options.BatchDelay > TimeSpan.Zero)
            {
                await Task.Delay(_options.BatchDelay, _timeProvider, ct);
            }

            var checkpointLag = await ApplyCheckpointScope(dbContext.Events, checkpointScope)
                .LongCountAsync(e => e.Sequence > status.Position, ct);
            EventStoreDaemonDiagnostics.BatchCompleted(
                projection.Name,
                "projection",
                events.Count,
                _timeProvider.GetElapsedTime(startedAt),
                checkpointLag);
            _serviceProvider.GetService<DaemonHealthMonitor>()?.Heartbeat<TDbContext>(projection.Name, "projection", checkpointScope);
            return true;
        }
        catch (Exception ex)
        {
            // Release the batch's write lock before a separate context records the fault.
            if (dbContext.Database.CurrentTransaction == transaction)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            var failedSequence = events.FirstOrDefault(e => e.Sequence > status.Position)?.Sequence;
            _logger.LogError(ex,
                "Error processing event at sequence {Sequence} for projection {Projection}",
                failedSequence, projection.Name);

            // Keep the last committed checkpoint, excluding any progress from this batch.
            using var errorScope = _serviceProvider.CreateScope();
            var errorContext = errorScope.ServiceProvider.GetRequiredService<TDbContext>();
            var errorStatus = await errorContext.Set<DbProjectionStatus>()
                .WithName(projection.Name)
                .FirstAsync(s => s.CheckpointScope == status.CheckpointScope && s.TenantId == status.TenantId, ct);

            errorStatus.State = ProjectionState.Faulted;
            errorStatus.LastError = ex.ToString();
            errorStatus.FailedEventSequence = failedSequence;
            await errorContext.SaveChangesAsync(ct);
            EventStoreDaemonDiagnostics.Failed(projection.Name, "projection");
            await PublishFaultAsync(
                projection.Name,
                errorStatus,
                ex,
                ct);

            throw;
        }
    }

    private async Task<IReadOnlyList<CheckpointScopeKey>> GetCheckpointScopesAsync(
        string projectionName,
        CancellationToken ct)
    {
        if (_options.CheckpointScope == CheckpointScope.Global)
        {
            return [CheckpointScopeKey.Global];
        }

        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();

        var eventTenantIds = await dbContext.Events
            .AsNoTracking()
            .Select(e => e.TenantId)
            .Distinct()
            .ToListAsync(ct);

        var checkpointTenantIds = await dbContext.Set<DbProjectionStatus>()
            .WithName(projectionName)
            .AsNoTracking()
            .Where(s => s.CheckpointScope == CheckpointScope.Tenant)
            .Select(s => s.TenantId)
            .Distinct()
            .ToListAsync(ct);

        return eventTenantIds
            .Concat(checkpointTenantIds)
            .Distinct()
            .OrderBy(tenantId => tenantId)
            .Select(CheckpointScopeKey.Tenant)
            .ToArray();
    }

    private static IQueryable<DbEvent> ApplyCheckpointScope(
        IQueryable<DbEvent> query,
        CheckpointScopeKey checkpointScope)
    {
        return checkpointScope.IsTenant
            ? query.Where(e => e.TenantId == checkpointScope.TenantId)
            : query;
    }

    private async ValueTask PublishFaultAsync(
        string identity,
        DbProjectionStatus status,
        Exception exception,
        CancellationToken ct)
    {
        var notification = new DaemonFaultNotification(
            identity,
            "projection",
            status.State.ToString(),
            status.CheckpointScope,
            status.CheckpointScope == CheckpointScope.Tenant ? status.TenantId : null,
            status.FailedEventSequence,
            exception,
            _timeProvider.GetUtcNow());

        foreach (var observer in _serviceProvider.GetServices<IDaemonFaultObserver>())
        {
            try
            {
                await observer.OnFaultAsync(notification, ct);
            }
            catch (Exception observerException)
            {
                _logger.LogWarning(
                    observerException,
                    "Daemon fault observer {ObserverType} failed for projection {Projection}",
                    observer.GetType(),
                    identity);
            }
        }
        _serviceProvider.GetService<DaemonHealthMonitor>()?.Fault<TDbContext>(
            identity, "projection", new CheckpointScopeKey(status.CheckpointScope, status.TenantId), exception.Message);
    }
}
