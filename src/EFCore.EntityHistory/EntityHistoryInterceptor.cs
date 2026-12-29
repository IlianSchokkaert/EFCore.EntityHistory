using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EFCore.EntityHistory;

internal sealed class EntityHistoryInterceptor(UnitOfWork unitOfWork) : SaveChangesInterceptor
{
    // The logs that the last save of each context made. A scoped context factory gives several contexts this interceptor.
    private readonly ConditionalWeakTable<DbContext, List<Log>> _made = [];

    private EventHandler<SaveChangesFailedEventArgs>? _dropWhenFailed;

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

    public override void SaveChangesCanceled(DbContextEventData eventData) => DropLogs(eventData.Context!);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        DropLogs(eventData.Context!);
        return Task.CompletedTask;
    }

    /// <summary>Takes the logs of a save that didn't keep them out of the context, so that they aren't left as changes.</summary>
    private void DropLogs(DbContext context)
    {
        if (!_made.TryGetValue(context, out var logs))
        {
            return;
        }

        _made.Remove(context);
        foreach (var log in logs)
        {
            var entry = context.Entry(log);
            if (entry.State == EntityState.Added)
            {
                entry.State = EntityState.Detached;
            }
        }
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
        _made.Remove(context);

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

                // Left by a save that didn't keep its logs and didn't fail in a way that DropLogs hears of: one that a
                // later interceptor stopped before it started, or one that was told not to accept its changes. A new log
                // that the application added itself, made with TestLog, is left alone and saved.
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

        foreach (var entry in entries.Where(e => IsLogged(e) && !unitOfWork.IsPaused(e.Entity)))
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

        if (logs.Count == 0)
        {
            return;
        }

        // The event and not SaveChangesFailed of the interceptor: Entity Framework doesn't call that one for a
        // DbUpdateConcurrencyException. First taken off, so that a context has it once.
        _dropWhenFailed ??= (sender, _) => DropLogs((DbContext)sender!);
        context.SaveChangesFailed -= _dropWhenFailed;
        context.SaveChangesFailed += _dropWhenFailed;

        _made.AddOrUpdate(context, logs);
        context.AddRange(logs);
    }

    private static bool IsLogged(EntityEntry entry) =>
        entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
        && entry.Entity is IEntity
        && !Attribute.IsDefined(entry.Metadata.ClrType, typeof(NotLoggedAttribute));
}
