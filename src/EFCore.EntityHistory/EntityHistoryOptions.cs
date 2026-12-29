namespace EFCore.EntityHistory;

/// <summary>What an application can choose when it registers the library.</summary>
public sealed class EntityHistoryOptions
{
    /// <summary>
    /// Gives the actor of a scope, from the services of that scope. Asked at each save, so that it can give the user of
    /// the moment. When it gives null, the actor is <c>Anonymous</c>. An actor that is set on the
    /// <see cref="UnitOfWork"/> wins.
    /// </summary>
    public Func<IServiceProvider, string?>? Actor { get; set; }
}
