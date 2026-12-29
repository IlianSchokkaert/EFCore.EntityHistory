using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EFCore.EntityHistory;

internal sealed class EntityHistoryInterceptor(UnitOfWork unitOfWork) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        // Without async, everything below completes synchronously, so this never blocks.
        LogSaveAsync(eventData.Context!, async: false, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await LogSaveAsync(eventData.Context!, async: true, cancellationToken);
        return result;
    }

    private async Task LogSaveAsync(DbContext context, bool async, CancellationToken cancellationToken)
    {
        var tracker = context.ChangeTracker;

        // Entity Framework would otherwise do this after the interceptors, and the removed children would be missed.
        if (tracker.CascadeDeleteTiming == CascadeTiming.OnSaveChanges || tracker.DeleteOrphansTiming == CascadeTiming.OnSaveChanges)
        {
            tracker.CascadeChanges();
        }

        var entries = tracker.Entries().ToList();

        foreach (var entry in entries)
        {
            if (entry.Entity is not Log log)
            {
                continue;
            }

            switch (entry.State)
            {
                case EntityState.Modified or EntityState.Deleted:
                    throw new InvalidOperationException("A log can't be changed or removed by a save.");

                // Left by a save that failed. Dropped here and not when it fails, because Entity Framework doesn't tell
                // an interceptor about every failure (not about a DbUpdateConcurrencyException, for one). A new log that
                // the application added itself, made with TestLog, is left alone and saved.
                case EntityState.Added when log.MadeBySave:
                    entry.State = EntityState.Detached;
                    break;
            }
        }

        if (unitOfWork.LoggingPaused)
        {
            return;
        }

        RootEntityFinder.Check(context.Model);

        var roots = new RootEntityFinder(context, entries, unitOfWork.Subject);
        var actor = unitOfWork.Actor; // asked once for the whole save
        var logs = new List<Log>();

        foreach (var entry in entries.Where(IsLogged))
        {
            var entity = RootEntityFinder.ReferenceTo(entry);
            var (changeType, change) = ChangeWriter.Write(entry);
            if (change is null)
            {
                continue;
            }

            var root = await roots.FindAsync(entry, async, cancellationToken);

            logs.Add(new Log
            {
                Id = Guid.NewGuid(),
                EntityType = entity.Type,
                EntityId = entity.Id,
                RootEntityType = root.Type,
                RootEntityId = root.Id,
                ChangeType = changeType,
                Change = change,
                Timestamp = DateTime.UtcNow,
                Actor = actor,
                UnitOfWorkId = unitOfWork.Id,
                MadeBySave = true
            });
        }

        context.AddRange(logs);
    }

    private static bool IsLogged(EntityEntry entry) =>
        entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
        && entry.Entity is IEntity
        && !Attribute.IsDefined(entry.Metadata.ClrType, typeof(NotLoggedAttribute));
}
