namespace EFCore.EntityHistory;

/// <summary>
/// One piece of work of the application, like a web request or a background job. Lives as long as its scope. The services
/// make one per scope. Make one yourself only for a context that you make yourself, like in a test.
/// </summary>
public sealed class UnitOfWork
{
    private readonly Func<string?>? _findActor;
    private string? _actor;
    private bool _actorIsSet;
    private readonly List<ClassPause> _classPauses = [];

    /// <summary>Makes a unit of work whose actor is <c>Anonymous</c> until it is set.</summary>
    public UnitOfWork() { }

    /// <summary>Makes a unit of work that asks for its actor each time it is needed, until one is set.</summary>
    /// <param name="actor">Gives the actor of the moment, or null when there is none.</param>
    public UnitOfWork(Func<string?> actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        _findActor = actor;
    }

    /// <summary>The ID that all logs of this unit of work share.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>
    /// Who makes the changes. Until it is set, it is what the application gave at registration, see
    /// <see cref="EntityHistoryOptions.Actor"/>, or else <c>Anonymous</c>.
    /// </summary>
    public string Actor
    {
        get => _actorIsSet ? _actor! : _findActor?.Invoke() ?? "Anonymous";
        set => (_actor, _actorIsSet) = (value, true);
    }

    /// <summary>
    /// What the work is about, like the order that is paid with a gift card. It becomes the root entity of changed
    /// entities whose class has no <see cref="ParentAttribute"/>.
    /// </summary>
    public EntityReference? Subject { get; set; }

    /// <summary>Whether saves are made without logging them. A pause for one class doesn't count.</summary>
    public bool LoggingPaused { get; private set; }

    /// <summary>Why the logging of everything is paused. Not kept in the database.</summary>
    public string? PauseReason { get; private set; }

    /// <summary>Pauses the logging of everything until the result is disposed.</summary>
    public IDisposable PauseLogging(string reason)
    {
        var pause = new Pause(this, LoggingPaused, PauseReason);
        (LoggingPaused, PauseReason) = (true, reason);
        return pause;
    }

    /// <summary>
    /// Pauses the logging of one class, and of the classes derived from it, until the result is disposed. Other changes
    /// in the same save are logged as always.
    /// </summary>
    /// <typeparam name="TEntity">The class whose changes aren't logged. A base class or an interface works too.</typeparam>
    /// <param name="reason">Why, for who reads the code. Not kept.</param>
    public IDisposable PauseLogging<TEntity>(string reason) where TEntity : class
    {
        var pause = new ClassPause(this, typeof(TEntity), reason);
        _classPauses.Add(pause);
        return pause;
    }

    /// <summary>Whether the changes to this entity aren't logged now, by a pause of everything or of its class.</summary>
    internal bool IsPaused(object entity) => LoggingPaused || _classPauses.Exists(pause => pause.Class.IsInstanceOfType(entity));

    private sealed record ClassPause(UnitOfWork UnitOfWork, Type Class, string Reason) : IDisposable
    {
        public void Dispose() => UnitOfWork._classPauses.RemoveAll(pause => ReferenceEquals(pause, this));
    }

    private sealed class Pause(UnitOfWork unitOfWork, bool wasPaused, string? previousReason) : IDisposable
    {
        public void Dispose() => (unitOfWork.LoggingPaused, unitOfWork.PauseReason) = (wasPaused, previousReason);
    }
}
