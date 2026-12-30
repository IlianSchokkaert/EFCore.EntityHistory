namespace EFCore.EntityHistory.Testing;

/// <summary>Makes logs for the tests of an application, like those of a page that shows the history.</summary>
public static class TestLog
{
    /// <summary>
    /// Give it as the root to make a log without a root entity, as a table can have them from before the library. Only a
    /// table that allows an empty root keeps such a log.
    /// </summary>
    public static EntityReference NoRoot { get; } = new(string.Empty, string.Empty);

    /// <summary>Makes a log as a save would. Add it to a context and save, and it is kept like any other log.</summary>
    /// <param name="entity">The entity that changed.</param>
    /// <param name="changeType">What happened to it.</param>
    /// <param name="change">What changed, as JSON.</param>
    /// <param name="timestamp">When, in UTC. Without it: now.</param>
    /// <param name="actor">
    /// Who made the change. Null makes a log without an actor, as a table can have them from before the library. Only a
    /// table that allows an empty actor keeps such a log.
    /// </param>
    /// <param name="root">
    /// The entity whose history the log is part of. Without it: <paramref name="entity"/>. <see cref="NoRoot"/> makes a
    /// log without one.
    /// </param>
    /// <param name="unitOfWorkId">The unit of work the change was made in. Without it: a new one.</param>
    /// <param name="id">The ID of the log. Without it: a new one.</param>
    public static Log Create(
        EntityReference entity,
        ChangeType changeType = ChangeType.Create,
        string change = "{}",
        DateTime? timestamp = null,
        string? actor = "Anonymous",
        EntityReference? root = null,
        Guid? unitOfWorkId = null,
        Guid? id = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        root = ReferenceEquals(root, NoRoot) ? null : root ?? entity;

        return new Log
        {
            Id = id ?? Guid.NewGuid(),
            EntityType = entity.Type,
            EntityId = entity.Id,
            RootEntityType = root?.Type!,
            RootEntityId = root?.Id!,
            ChangeType = changeType,
            Change = change,
            Timestamp = timestamp ?? DateTime.UtcNow,
            Actor = actor!,
            UnitOfWorkId = unitOfWorkId ?? Guid.NewGuid()
        };
    }
}
