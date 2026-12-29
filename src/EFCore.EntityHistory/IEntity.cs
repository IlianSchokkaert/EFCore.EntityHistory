namespace EFCore.EntityHistory;

/// <summary>What a class needs to be logged.</summary>
public interface IEntity
{
    /// <summary>The ID of the entity.</summary>
    Guid Id { get; }
}
