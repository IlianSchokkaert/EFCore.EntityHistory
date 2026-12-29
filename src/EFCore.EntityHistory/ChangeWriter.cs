using System.Collections;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EFCore.EntityHistory;

/// <summary>Writes what happened to an entity as JSON.</summary>
internal static class ChangeWriter
{
    // Keeps letters like é readable.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    /// <summary>The change is null when no logged field is part of it.</summary>
    public static (ChangeType Type, string? Change) Write(EntityEntry entry)
    {
        var fields = entry.Metadata.GetFlattenedProperties().Where(IsLogged);
        var known = fields.Where(f => !IsMadeByDatabase(f, entry));

        var (type, change) = entry.State switch
        {
            EntityState.Added => (ChangeType.Create, FilledIn(known, entry.CurrentValues)),
            EntityState.Deleted => (ChangeType.Delete, FilledIn(fields, entry.OriginalValues)),
            _ when IsMarkedAsDeleted(entry) => (ChangeType.Delete, FilledIn(known, entry.CurrentValues)),
            _ => (ChangeType.Update, Changed(fields, entry))
        };

        return (type, change.Count == 0 ? null : JsonSerializer.Serialize(change, Json));
    }

    private static Dictionary<string, object?> FilledIn(IEnumerable<IProperty> fields, PropertyValues values)
    {
        var change = new Dictionary<string, object?>();
        foreach (var field in fields)
        {
            if (Value(field, values) is { } value)
            {
                change[NameOf(field)] = value;
            }
        }

        return change;
    }

    // As JsonDiffPatch writes the difference between two objects that leave out their empty fields, like the snapshots of
    // a create and a delete do: [old, new] for a changed value, [new] for an added one and [old, 0, 0] for a removed one.
    private static Dictionary<string, object?> Changed(IEnumerable<IProperty> fields, EntityEntry entry)
    {
        var change = new Dictionary<string, object?>();
        foreach (var field in fields)
        {
            if (field.GetValueComparer().Equals(entry.OriginalValues[field], entry.CurrentValues[field]))
            {
                continue;
            }

            object?[]? difference = (Value(field, entry.OriginalValues), Value(field, entry.CurrentValues)) switch
            {
                (null, null) => null,
                (null, var current) => [current],
                (var original, null) => [original, 0, 0],
                var (original, current) => [original, current]
            };

            if (difference is not null)
            {
                change[NameOf(field)] = difference;
            }
        }

        return change;
    }

    private static bool IsMarkedAsDeleted(EntityEntry entry) =>
        entry.Metadata.GetProperties().FirstOrDefault(p => Has<DeletionMarkAttribute>(p)) is { } mark
        && entry.OriginalValues[mark] is not true
        && entry.CurrentValues[mark] is true;

    // Such a value, like a default, an identity or a computed column, isn't known yet when the log is made.
    private static bool IsMadeByDatabase(IProperty field, EntityEntry entry) =>
        entry.State == EntityState.Added
            ? field.ValueGenerated.HasFlag(ValueGenerated.OnAdd)
                && (Equals(entry.CurrentValues[field], field.Sentinel)
                    || (field.DeclaringType is IEntityType && entry.Property(field).IsTemporary))
            : field.ValueGenerated.HasFlag(ValueGenerated.OnUpdate)
                && field.GetValueComparer().Equals(entry.OriginalValues[field], entry.CurrentValues[field]);

    // The value as the database keeps it, so an enum saved as text is logged as text.
    private static object? Value(IProperty field, PropertyValues values)
    {
        var value = values[field];
        return field.GetTypeMapping().Converter is { } converter ? converter.ConvertToProvider(value) : value;
    }

    private static bool IsLogged(IProperty field)
    {
        if (IsList(field.ClrType) || IsList(field.GetTypeMapping().Converter?.ProviderClrType) || Has<NotLoggedAttribute>(field))
        {
            return false;
        }

        for (var owner = field.DeclaringType; owner is IComplexType complex; owner = complex.ComplexProperty.DeclaringType)
        {
            if (Has<NotLoggedAttribute>(complex.ComplexProperty))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsList(Type? type) => type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type);

    // A field of a complex property is named like Address.City.
    private static string NameOf(IPropertyBase field) =>
        field.DeclaringType is IComplexType complex ? $"{NameOf(complex.ComplexProperty)}.{field.Name}" : field.Name;

    internal static bool Has<TAttribute>(IPropertyBase field) where TAttribute : Attribute =>
        field.PropertyInfo is { } property && Attribute.IsDefined(property, typeof(TAttribute));
}
