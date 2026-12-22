using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EventStoreCore;

internal sealed class EntityOutboxInterceptor<TDbContext>(
    EntityOutboxCapture<TDbContext> capture,
    SequenceCommitOrderInterceptor commitOrder,
    bool deferCapture) : SaveChangesInterceptor
    where TDbContext : DbContext
{
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        Capture(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Capture(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        capture.Complete(eventData.Context, discard: false);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        capture.Complete(eventData.Context, discard: false);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesCanceled(DbContextEventData eventData)
        => capture.Complete(eventData.Context, discard: true);

    public override Task SaveChangesCanceledAsync(
        DbContextEventData eventData,
        CancellationToken cancellationToken = default)
    {
        capture.Complete(eventData.Context, discard: true);
        return Task.CompletedTask;
    }

    private void Capture(DbContext? dbContext)
    {
        if (deferCapture || dbContext is null)
        {
            return;
        }

        try
        {
            capture.BeginSave(dbContext);
            capture.Capture(dbContext);
        }
        catch
        {
            // SavingChanges runs outside EF's try/catch.
            capture.Complete(dbContext, discard: true);
            commitOrder.EndSave(dbContext);
            throw;
        }
    }
}
