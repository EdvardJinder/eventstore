using System.Runtime.CompilerServices;
using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EventStoreCore;

internal sealed class InlineEventHandlerInterceptor<TDbContext>(
    IServiceProvider serviceProvider,
    InlineEventHandlerConfiguration<TDbContext> configuration,
    EntityOutboxCapture<TDbContext>? outboxCapture,
    SequenceCommitOrderInterceptor? commitOrder,
    EventTypeRegistry? eventTypes,
    IEventStoreSerializer? serializer) : SaveChangesInterceptor
    where TDbContext : DbContext
{
    private readonly ConditionalWeakTable<DbContext, DispatchState> _states = new();
    private readonly IEventStoreSerializer _serializer =
        serializer ?? new SystemTextJsonEventStoreSerializer();

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        DispatchAsync(eventData.Context, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await DispatchAsync(eventData.Context, cancellationToken);
        return result;
    }

    private async Task DispatchAsync(DbContext? dbContext, CancellationToken ct)
    {
        if (dbContext is null)
        {
            return;
        }

        var state = _states.GetValue(dbContext, _ => new DispatchState());
        if (state.IsDispatching)
        {
            throw new InvalidOperationException(
                "Inline event handlers cannot call SaveChanges. Mutate tracked state and let the outer save commit it.");
        }

        state.IsDispatching = true;
        try
        {
            outboxCapture?.BeginSave(dbContext);
            var scopedContext = serviceProvider.GetService(typeof(TDbContext));
            if (!ReferenceEquals(scopedContext, dbContext))
            {
                throw new InvalidOperationException(
                    $"Inline event handlers for '{typeof(TDbContext).FullName}' must be resolved from the same DI scope as the committing DbContext.");
            }

            dbContext.ChangeTracker.DetectChanges();
            var streamEvents = dbContext.ChangeTracker.Entries<DbEvent>()
                .Where(entry => entry.State == EntityState.Added)
                .Select(entry => entry.Entity)
                .OrderBy(item => item.StreamType, StringComparer.Ordinal)
                .ThenBy(item => item.StreamId)
                .ThenBy(item => item.Version)
                .ToArray();
            var initialStreamEventIds = streamEvents.Select(item => item.EventId).ToHashSet();
            var dispatchedCount = 0;

            async Task<bool> DispatchEnvelopeAsync(IEventEnvelope envelope, InlineEventSource source)
            {
                var handled = false;
                foreach (var registration in configuration.Registrations)
                {
                    if (registration.EventType != envelope.EventType || (registration.Sources & source) == 0)
                    {
                        continue;
                    }

                    if (!handled && ++dispatchedCount > configuration.MaxDispatchCount)
                    {
                        throw new InvalidOperationException(
                            $"Inline event dispatch exceeded the configured limit of {configuration.MaxDispatchCount} source envelopes.");
                    }

                    handled = true;
                    ct.ThrowIfCancellationRequested();
                    await registration.Handle(serviceProvider, envelope, ct);
                    EnsureNoStreamAppends(dbContext, initialStreamEventIds);
                }

                return handled;
            }

            foreach (var item in streamEvents)
            {
                ct.ThrowIfCancellationRequested();
                await DispatchEnvelopeAsync(item.ToEvent(eventTypes, _serializer), InlineEventSource.Stream);
            }

            if (outboxCapture is not null)
            {
                await outboxCapture.CaptureInlineAsync(
                    dbContext,
                    envelope => DispatchEnvelopeAsync(envelope, InlineEventSource.EntityOutbox),
                    ct);
            }
        }
        catch
        {
            // A handler or factory may fail before EF starts reporting save failures.
            outboxCapture?.Complete(dbContext, discard: true);
            commitOrder?.EndSave(dbContext);
            throw;
        }
        finally
        {
            state.IsDispatching = false;
        }
    }

    private static void EnsureNoStreamAppends(
        DbContext dbContext,
        HashSet<Guid> initialStreamEventIds)
    {
        var appended = dbContext.ChangeTracker.Entries<DbEvent>()
            .Where(entry => entry.State == EntityState.Added)
            .Select(entry => entry.Entity.EventId)
            .FirstOrDefault(eventId => !initialStreamEventIds.Contains(eventId));
        if (appended != Guid.Empty)
        {
            throw new InvalidOperationException(
                "Inline event handlers cannot append stream events. Use a command boundary or durable subscription for cross-stream reactions.");
        }
    }

    private sealed class DispatchState
    {
        internal bool IsDispatching { get; set; }
    }
}
