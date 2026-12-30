namespace EFCore.EntityHistory;

/// <summary>What happened to an entity.</summary>
public enum ChangeType
{
    /// <summary>The entity was added.</summary>
    Create = 1,

    /// <summary>The entity was changed.</summary>
    Update = 2,

    /// <summary>The entity was removed or marked as deleted.</summary>
    Delete = 3
}

/// <summary>
/// The record of one change to one entity. Only the library makes them: a save does, and
/// <see cref="Testing.TestLog"/> for a test.
/// </summary>
public class Log
{
    /// <summary>For Entity Framework. Not sealed and not internal, because lazy-loading proxies derive from every entity class.</summary>
    protected internal Log() { }

    /// <summary>The ID of the log.</summary>
    public Guid Id { get; internal init; }

    /// <summary>The class name of the entity that changed, with the namespace.</summary>
    public string EntityType { get; internal init; } = null!;

    /// <summary>The ID of the entity that changed.</summary>
    public string EntityId { get; internal init; } = null!;

    /// <summary>
    /// The class name of the entity whose history this log is part of, with the namespace. A save always fills it in. It
    /// is only null in a row from before the library, in a table of your own that allows that.
    /// </summary>
    public string RootEntityType { get; internal init; } = null!;

    /// <summary>
    /// The ID of the entity whose history this log is part of. A save always fills it in. It is only null in a row from
    /// before the library, in a table of your own that allows that.
    /// </summary>
    public string RootEntityId { get; internal init; } = null!;

    /// <summary>What happened to the entity.</summary>
    public ChangeType ChangeType { get; internal init; }

    /// <summary>
    /// JSON. For a create or delete: each filled-in field with its value. For an update: each changed field with its old
    /// and new value, in the format of JsonDiffPatch. An empty field is left out: a field that gets its first value is
    /// written as <c>[new]</c>, and one that is emptied as <c>[old, 0, 0]</c>.
    /// </summary>
    public string Change { get; internal init; } = null!;

    /// <summary>The date and time of the change, in UTC.</summary>
    public DateTime Timestamp { get; internal init; }

    /// <summary>
    /// Who made the change. A save always fills it in. It is only null in a row from before the library, in a table of
    /// your own that allows that.
    /// </summary>
    public string Actor { get; internal init; } = null!;

    /// <summary>The unit of work the change was made in.</summary>
    public Guid UnitOfWorkId { get; internal init; }

    /// <summary>
    /// Whether a save made this log for its own changes. When that save doesn't keep it, the log is dropped and made
    /// again. Not a public property, so it is no column.
    /// </summary>
    internal bool MadeBySave { get; init; }
}
