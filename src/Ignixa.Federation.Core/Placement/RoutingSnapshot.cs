using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The directory facts one <see cref="IShardRouter.Resolve"/> call may use, read for exactly one query and pinned to
/// the routing state it was read under.
/// </summary>
/// <remarks>
/// The collections hold only the records the query needs, including both sides of every relevant mapping. An empty
/// collection is a proven miss, never "not loaded". They are copied on construction and cannot be mutated.
/// </remarks>
/// <param name="RegistryVersion">The pinned <c>ShardRegistry.Version</c>: 64 lowercase hex characters.</param>
/// <param name="Generation">The positive routing generation; fixed at 1.</param>
/// <param name="PolicyVersion">The positive <see cref="PlacementPolicy.Version"/> the snapshot was read under.</param>
/// <param name="CatalogVersion">
/// The non-negative directory watermark: a diagnostic snapshot position, not a compare-and-swap token.
/// </param>
/// <param name="Query">The input the snapshot was read for.</param>
/// <param name="Assignments">The assignments relevant to <paramref name="Query"/>.</param>
/// <param name="Identities">The identity rows relevant to <paramref name="Query"/>.</param>
public sealed partial record RoutingSnapshot(
    string RegistryVersion,
    long Generation,
    int PolicyVersion,
    long CatalogVersion,
    PlacementInput Query,
    IReadOnlyList<Assignment> Assignments,
    IReadOnlyList<IdentityRecord> Identities)
{
    /// <summary>Gets the pinned registry version.</summary>
    public string RegistryVersion { get; } = ValidRegistryVersion(RegistryVersion, nameof(RegistryVersion));

    /// <summary>Gets the routing generation.</summary>
    public long Generation { get; } = PlacementGuard.Positive(Generation, nameof(Generation));

    /// <summary>Gets the policy version the snapshot was read under.</summary>
    public int PolicyVersion { get; } = PolicyVersion >= 1 ? PolicyVersion : throw new ArgumentOutOfRangeException(nameof(PolicyVersion));

    /// <summary>Gets the directory watermark.</summary>
    public long CatalogVersion { get; } = CatalogVersion >= 0 ? CatalogVersion : throw new ArgumentOutOfRangeException(nameof(CatalogVersion));

    /// <summary>Gets the input the snapshot was read for.</summary>
    public PlacementInput Query { get; } = Query ?? throw new ArgumentNullException(nameof(Query));

    /// <summary>Gets the assignments relevant to <see cref="Query"/>.</summary>
    public IReadOnlyList<Assignment> Assignments { get; } = Copy(Assignments, nameof(Assignments));

    /// <summary>Gets the identity rows relevant to <see cref="Query"/>.</summary>
    public IReadOnlyList<IdentityRecord> Identities { get; } = Copy(Identities, nameof(Identities));

    private static string ValidRegistryVersion(string value, string name)
    {
        ArgumentNullException.ThrowIfNull(value, name);
        return RegistryVersionPattern().IsMatch(value)
            ? value
            : throw new ArgumentException("Registry version must be 64 lowercase hex characters.", name);
    }

    private static ReadOnlyCollection<T> Copy<T>(IReadOnlyList<T> items, string name)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(items, name);
        T[] copy = [.. items];
        return copy.Contains(null)
            ? throw new ArgumentException("Must not contain null.", name)
            : Array.AsReadOnly(copy);
    }

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegistryVersionPattern();
}
