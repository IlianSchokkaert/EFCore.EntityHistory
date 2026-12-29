namespace EFCore.EntityHistory.Tests.Domain;

public class Product : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? Name { get; set; }
    [NotLogged] public string? Supplier { get; set; }
    [DeletionMark] public bool IsDeleted { get; set; }
}

public class ProductPart : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [Parent] public Guid ProductId { get; set; }
}
