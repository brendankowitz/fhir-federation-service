using System.Collections.Immutable;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// One object in a registered schema, as the schema-shape check compares it: its name and type, and named parts that
/// each hold one canonical description, such as <c>column [State]</c> holding
/// <c>varchar(16) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL</c>.
/// </summary>
/// <remarks>
/// An object is identified by its name and type together: a table and a user-defined type may share a name. Parts are
/// compared as exact strings; <see cref="SchemaShapeReader"/> builds them from the catalog views, so the manifest and a
/// live database spell them the same way.
/// </remarks>
internal sealed class SchemaObjectShape
{
    /// <param name="name">The object's name within its schema, unquoted.</param>
    /// <param name="type">The object's type, such as <c>USER_TABLE</c> or <c>CHECK_CONSTRAINT</c>.</param>
    /// <param name="parts">The object's parts, by name; held in ordinal order.</param>
    public SchemaObjectShape(string name, string type, IEnumerable<KeyValuePair<string, string>> parts)
    {
        Name = name;
        Type = type;
        Parts = parts.ToImmutableSortedDictionary(StringComparer.Ordinal, StringComparer.Ordinal);
    }

    /// <summary>Gets the object's name within its schema, unquoted.</summary>
    public string Name { get; }

    /// <summary>
    /// Gets the object's type: <c>sys.objects.type_desc</c>, or <c>TYPE</c> or <c>TABLE_TYPE</c> for a type.
    /// </summary>
    public string Type { get; }

    /// <summary>Gets the object's parts in ordinal order of their names.</summary>
    public ImmutableSortedDictionary<string, string> Parts { get; }
}
