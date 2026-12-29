namespace EFCore.EntityHistory;

/// <summary>
/// One piece of work of the application, like a web request or a background job. Lives as long as its scope. The services
/// make one per scope. Make one yourself only for a context that you make yourself, like in a test.
/// </summary>
public sealed class UnitOfWork
{
    /// <summary>The ID that all logs of this unit of work share.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Who makes the changes.</summary>
    public string Actor { get; set; } = "Anonymous";

    /// <summary>
    /// What the work is about, like the order that is paid with a gift card. It becomes the root entity of changed
    /// entities whose class has no <see cref="ParentAttribute"/>.
    /// </summary>
    public EntityReference? Subject { get; set; }

    /// <summary>Whether saves are made without logging them.</summary>
    public bool LoggingPaused { get; private set; }

    /// <summary>Why the logging is paused. Not kept in the database.</summary>
    public string? PauseReason { get; private set; }

    /// <summary>Pauses the logging until the result is disposed.</summary>
    public IDisposable PauseLogging(string reason)
    {
        var pause = new Pause(this, LoggingPaused, PauseReason);
        (LoggingPaused, PauseReason) = (true, reason);
        return pause;
    }

    private sealed class Pause(UnitOfWork unitOfWork, bool wasPaused, string? previousReason) : IDisposable
    {
        public void Dispose() => (unitOfWork.LoggingPaused, unitOfWork.PauseReason) = (wasPaused, previousReason);
    }
}
