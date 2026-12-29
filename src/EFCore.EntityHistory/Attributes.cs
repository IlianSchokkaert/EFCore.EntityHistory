namespace EFCore.EntityHistory;

/// <summary>
/// Marks the foreign key that holds the ID of the entity this one is part of, like the order of an order line.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ParentAttribute : Attribute;

/// <summary>Marks the yes/no field that says an entity is deleted while it stays in the database.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DeletionMarkAttribute : Attribute;

/// <summary>Marks a class or a field that isn't logged, like a password or personal data.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Property)]
public sealed class NotLoggedAttribute : Attribute;
