using System.Globalization;

namespace EFCore.EntityHistory;

/// <summary>Points to one entity.</summary>
/// <param name="Type">The name of its class, with the namespace.</param>
/// <param name="Id">Its ID as text.</param>
public sealed record EntityReference(string Type, string Id)
{
    /// <summary>Points to the <typeparamref name="TEntity"/> with this ID. With inheritance, use the concrete class.</summary>
    /// <exception cref="ArgumentException">The ID is an empty GUID.</exception>
    public static EntityReference To<TEntity>(object id) where TEntity : class =>
        id is Guid guid && guid == Guid.Empty
            ? throw new ArgumentException(
                $"The ID of this {typeof(TEntity).Name} is an empty GUID. Entity Framework fills in the ID of a new entity when it "
                + "is added to the context, so make the reference after that.", nameof(id))
            : new(NameOf(typeof(TEntity)), ToText(id));

    /// <summary>
    /// Takes the namespace off the name of a class, which is how the logs keep type names with
    /// <see cref="EntityTypeNames.WithoutNamespace"/>: <c>Shop.Sales.Order</c> becomes <c>Order</c>.
    /// </summary>
    /// <param name="typeName">The name of a class, like <see cref="Type"/> holds it.</param>
    public static string WithoutNamespace(string typeName)
    {
        ArgumentNullException.ThrowIfNull(typeName);

        // The name of the class itself ends where its type arguments start. Those keep their namespace.
        var end = typeName.IndexOf('`');
        var last = (end < 0 ? typeName.Length : end) - 1;
        var dot = last < 0 ? -1 : typeName.LastIndexOf('.', last);

        return typeName[(dot + 1)..];
    }

    // Not FullName: that has the assembly versions of type arguments in it.
    internal static string NameOf(Type type) => type.ToString();

    internal static string ToText(object id) => Convert.ToString(id, CultureInfo.InvariantCulture)!;
}
