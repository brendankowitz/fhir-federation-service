using System.Collections.Immutable;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// The objects of one registered schema, as the schema-shape check compares them; see <see cref="SchemaObjectShape"/>.
/// </summary>
internal sealed class SchemaShape
{
    /// <param name="set">The schema's name, which is the migration set's name.</param>
    /// <param name="objects">The schema's objects; held in ordinal order of name, then type.</param>
    /// <exception cref="ArgumentException">Two objects share a name and type.</exception>
    public SchemaShape(string set, IEnumerable<SchemaObjectShape> objects)
        : this(set, objects, [])
    {
    }

    /// <param name="set">The schema's name, which is the migration set's name.</param>
    /// <param name="objects">The schema's objects; held in ordinal order of name, then type.</param>
    /// <param name="discrepancies">
    /// What the reader found wrong with the schema itself rather than with one object, each a complete line: the schema
    /// is missing or spelled differently, or the catalog lists objects or columns the objects do not hold.
    /// </param>
    /// <exception cref="ArgumentException">Two objects share a name and type.</exception>
    public SchemaShape(string set, IEnumerable<SchemaObjectShape> objects, IEnumerable<string> discrepancies)
    {
        Set = set;
        Discrepancies = [.. discrepancies];
        Objects = [.. objects.OrderBy(o => o.Name, StringComparer.Ordinal).ThenBy(o => o.Type, StringComparer.Ordinal)];
        for (var i = 1; i < Objects.Length; i++)
        {
            if (Compare(Objects[i - 1], Objects[i]) == 0)
            {
                throw new ArgumentException(
                    $"The schema shape for '{set}' names {Describe(Objects[i])} twice.", nameof(objects));
            }
        }
    }

    /// <summary>Gets the schema's name, which is the migration set's name.</summary>
    public string Set { get; }

    /// <summary>Gets the schema's objects in ordinal order of name, then type.</summary>
    public ImmutableArray<SchemaObjectShape> Objects { get; }

    /// <summary>
    /// Gets what the reader found wrong with the schema itself; empty for a manifest's shape and for a fully resolved
    /// read. Each is a difference in its own right.
    /// </summary>
    public ImmutableArray<string> Discrepancies { get; }

    /// <summary>
    /// Lists how <paramref name="found"/> differs from this expected shape: first its
    /// <see cref="Discrepancies"/>, then one line per missing object, extra object or differing part, in object order.
    /// </summary>
    /// <param name="found">The shape read from a database, for the same schema.</param>
    /// <returns>The differences; empty when the shapes match.</returns>
    public IEnumerable<string> Differences(SchemaShape found)
    {
        foreach (var discrepancy in found.Discrepancies)
        {
            yield return discrepancy;
        }

        int e = 0, f = 0;
        while (e < Objects.Length || f < found.Objects.Length)
        {
            var order = e == Objects.Length ? 1
                : f == found.Objects.Length ? -1
                : Compare(Objects[e], found.Objects[f]);
            if (order < 0)
            {
                yield return $"{Describe(Objects[e++])}: expected, not found";
            }
            else if (order > 0)
            {
                yield return $"{Describe(found.Objects[f++])}: found, not in the manifest";
            }
            else
            {
                foreach (var difference in PartDifferences(Objects[e++], found.Objects[f++]))
                {
                    yield return difference;
                }
            }
        }
    }

    private IEnumerable<string> PartDifferences(SchemaObjectShape expected, SchemaObjectShape found)
    {
        var keys = expected.Parts.Keys.Union(found.Parts.Keys).Order(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var hasExpected = expected.Parts.TryGetValue(key, out var expectedValue);
            var hasFound = found.Parts.TryGetValue(key, out var foundValue);
            if (hasExpected && hasFound && string.Equals(expectedValue, foundValue, StringComparison.Ordinal))
            {
                continue;
            }

            yield return $"{Describe(expected)} {key}: expected {Quote(hasExpected, expectedValue)}, " +
                $"found {Quote(hasFound, foundValue)}";
        }
    }

    private string Describe(SchemaObjectShape shape) => $"[{Set}].[{shape.Name}] ({shape.Type})";

    private static string Quote(bool present, string? value) => present ? $"'{value}'" : "none";

    private static int Compare(SchemaObjectShape left, SchemaObjectShape right)
    {
        var byName = string.CompareOrdinal(left.Name, right.Name);
        return byName != 0 ? byName : string.CompareOrdinal(left.Type, right.Type);
    }
}
