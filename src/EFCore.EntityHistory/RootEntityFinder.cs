using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EFCore.EntityHistory;

/// <summary>Finds the entity whose history a log is part of. Made for one save.</summary>
internal sealed class RootEntityFinder(DbContext context, List<EntityEntry> entries, EntityReference? subject)
{
    private static readonly MethodInfo LoadMethod =
        typeof(RootEntityFinder).GetMethod(nameof(LoadAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;

    // What is wrong with the parent fields of a model, found once. Empty when nothing is.
    private static readonly ConditionalWeakTable<IModel, string> Problems = [];

    private readonly Dictionary<(IEntityType, object), Node> _loaded = [];
    private Dictionary<(IEntityType, object), EntityEntry>? _tracked;

    /// <summary>An entity on the way up, with the value of its parent field.</summary>
    private sealed record Node(EntityReference Reference, IEntityType Type, object? ParentId);

    /// <summary>
    /// Refuses a model with a parent field that can't be followed, whichever entity is saved. Otherwise the mistake
    /// would only show when an entity of that one class is saved, which can be long after the first save. A parent field
    /// that no save follows, on a class that is never logged and that is no parent of a logged one, is left alone.
    /// </summary>
    public static void Check(IModel model)
    {
        var problems = Problems.GetValue(model, static model => string.Join(
            Environment.NewLine,
            Followed(model)
                .SelectMany(type => type.GetProperties())
                .Where(field => ChangeWriter.Has<ParentAttribute>(field) && FindParentType(field) is null)
                .Distinct()
                .Select(NoForeignKey)));

        if (problems.Length > 0)
        {
            throw new InvalidOperationException(problems);
        }
    }

    /// <summary>Whether changes to entities of this class are logged, when nothing is paused.</summary>
    public static bool IsLogged(Type type) =>
        typeof(IEntity).IsAssignableFrom(type) && !Attribute.IsDefined(type, typeof(NotLoggedAttribute));

    // The classes whose parent field a save can follow: the logged ones, and every class on the way up from them. Such a
    // class above doesn't have to be logged itself.
    private static HashSet<IEntityType> Followed(IModel model)
    {
        var followed = new HashSet<IEntityType>();
        var next = new Stack<IEntityType>(model.GetEntityTypes().Where(type => IsLogged(type.ClrType)).Reverse());

        while (next.TryPop(out var type))
        {
            if (followed.Add(type) && ParentField(type) is { } field && FindParentType(field) is { } parent)
            {
                // The parent of an entity can be of a derived class, which can have a parent field of its own.
                foreach (var possible in parent.GetDerivedTypesInclusive())
                {
                    next.Push(possible);
                }
            }
        }

        return followed;
    }

    public static EntityReference ReferenceTo(EntityEntry entry)
    {
        if (entry.Entity is not IEntity entity)
        {
            var key = entry.Metadata.FindPrimaryKey()!.Properties[0];
            return ReferenceTo(entry.Metadata, key, entry.Property(key).CurrentValue!);
        }

        if (entry.Metadata.FindProperty(nameof(IEntity.Id)) is { } id && entry.Property(id).IsTemporary)
        {
            throw MadeByDatabase(id);
        }

        return new EntityReference(EntityReference.NameOf(entry.Metadata.ClrType), EntityReference.ToText(entity.Id));
    }

    public async Task<EntityReference> FindAsync(EntityEntry entry, bool async, CancellationToken cancellationToken)
    {
        var node = ToNode(entry);
        if (ParentField(node.Type) is null)
        {
            return subject ?? node.Reference;
        }

        // Parents can form a circle, so a parent that was taken before ends the search.
        var taken = new HashSet<EntityReference> { node.Reference };
        while (node.ParentId is { } parentId)
        {
            var parent = await ParentAsync(ParentField(node.Type)!, parentId, async, cancellationToken);
            if (!taken.Add(parent.Reference))
            {
                break;
            }

            node = parent;
        }

        return node.Reference;
    }

    private async Task<Node> ParentAsync(IProperty field, object id, bool async, CancellationToken cancellationToken)
    {
        var type = ParentType(field);
        var key = (type.GetRootType(), id);

        _tracked ??= Tracked();
        if (_tracked.TryGetValue(key, out var entry))
        {
            return ToNode(entry);
        }

        if (_loaded.TryGetValue(key, out var node))
        {
            return node;
        }

        // The database is only needed when the parent can have a parent itself, or can be of a derived class.
        var parent = type.GetDerivedTypesInclusive().Skip(1).Any() || ParentField(type) is not null
            ? await (Task<object?>)LoadMethod.MakeGenericMethod(type.ClrType)
                .Invoke(this, [type.FindPrimaryKey()!.Properties[0], id, async, cancellationToken])!
            : null;

        var actualType = parent is null ? type : context.Model.FindRuntimeEntityType(parent.GetType())!;
        var parentField = ParentField(actualType);

        return _loaded[key] = new Node(
            ReferenceTo(actualType, type.FindPrimaryKey()!.Properties[0], id),
            actualType,
            parent is null || parentField is null ? null : FilledIn(parentField, parentField.PropertyInfo!.GetValue(parent)));
    }

    // Not DbContext.Find: that skips a parent hidden by a query filter, and leaves the parent tracked.
    private async Task<object?> LoadAsync<TEntity>(IProperty key, object id, bool async, CancellationToken cancellationToken)
        where TEntity : class
    {
        // Equals and not ==: on two objects, == compares references, which only a relational provider turns into a
        // comparison of values.
        var query = context.Set<TEntity>().AsNoTracking().IgnoreQueryFilters().IgnoreAutoIncludes()
            .Where(e => Equals(EF.Property<object>(e, key.Name), id));

        return async ? await query.SingleOrDefaultAsync(cancellationToken) : query.SingleOrDefault();
    }

    // Once per save, because going through the change tracker for each log would be slow.
    private Dictionary<(IEntityType, object), EntityEntry> Tracked()
    {
        var tracked = new Dictionary<(IEntityType, object), EntityEntry>();
        foreach (var entry in entries)
        {
            if (entry.State != EntityState.Detached
                && !entry.Metadata.IsOwned()
                && entry.Metadata.FindPrimaryKey() is { Properties: [var key] })
            {
                tracked[(entry.Metadata.GetRootType(), entry.Property(key).CurrentValue!)] = entry;
            }
        }

        return tracked;
    }

    private static Node ToNode(EntityEntry entry)
    {
        object? parentId = null;
        if (ParentField(entry.Metadata) is { } field)
        {
            var property = entry.Property(field);
            if (property.IsTemporary)
            {
                throw MadeByDatabase(ParentType(field).FindPrimaryKey()!.Properties[0]);
            }

            // Removing an entity from its parent can already have emptied the current value.
            parentId = FilledIn(field, entry.State == EntityState.Deleted ? property.OriginalValue : property.CurrentValue);
        }

        return new Node(ReferenceTo(entry), entry.Metadata, parentId);
    }

    // Only an empty GUID is no ID. A number 0 can be one.
    private static object? FilledIn(IProperty field, object? value) =>
        AsKept(field, value) is Guid id && id == Guid.Empty ? null : value;

    private static IProperty? ParentField(IEntityType type) =>
        type.GetProperties().FirstOrDefault(p => ChangeWriter.Has<ParentAttribute>(p));

    private static IEntityType ParentType(IProperty field) =>
        FindParentType(field) ?? throw new InvalidOperationException(NoForeignKey(field));

    private static IEntityType? FindParentType(IProperty field) =>
        field.GetContainingForeignKeys()
            .FirstOrDefault(k => k.Properties.Count == 1 && k.PrincipalKey.IsPrimaryKey())?.PrincipalEntityType;

    private static string NoForeignKey(IProperty field) =>
        $"[Parent] on {field.DeclaringType.ShortName()}.{field.Name} needs a foreign key to the primary key of the parent.";

    private static EntityReference ReferenceTo(IEntityType type, IProperty key, object id) =>
        new(EntityReference.NameOf(type.ClrType), EntityReference.ToText(AsKept(key, id)!));

    private static object? AsKept(IProperty field, object? value) =>
        field.GetTypeMapping().Converter is { } converter ? converter.ConvertToProvider(value) : value;

    private static InvalidOperationException MadeByDatabase(IProperty key) =>
        new($"{key.DeclaringType.ShortName()}.{key.Name} is made by the database during the save, so the save can't be logged. "
            + "Set it in code, or save this entity first.");
}
