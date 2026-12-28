using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Every marker the register holds for one shard: the current marker, if one is registered, and every retired one,
/// kept forever. The reserved-id activation check exempts exactly these.
/// </summary>
/// <remarks>
/// The value checks the register's marker invariants: every marker is on this shard and one lineage token, at most one
/// per generation, with generations strictly increasing from the oldest retired marker to the current one; no marker
/// id is reused; and a retired marker exists only beside a current one, because registration retires the previous
/// marker in the same log entry. Constructing a value proves nothing.
/// </remarks>
public sealed class ShardMarkers
{
    /// <summary>Creates a shard's marker set.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="current">The current marker, or <see langword="null"/> when none is registered.</param>
    /// <param name="retired">The retired markers, oldest first.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="shard"/>, <paramref name="retired"/> or a retired marker is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// A marker is on another shard or lineage token; generations are not strictly increasing; a marker id is repeated;
    /// or retired markers exist with no current marker.
    /// </exception>
    public ShardMarkers(ShardAlias shard, RegisteredMarker? current, IReadOnlyList<RegisteredMarker> retired)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentNullException.ThrowIfNull(retired);
        RegisteredMarker[] copy = [.. retired];
        if (copy.Length > 0 && current is null)
        {
            throw new ArgumentException("A retired marker exists only beside the current one that retired it.", nameof(current));
        }

        RegisteredMarker[] all = current is null ? copy : [.. copy, current];
        HashSet<ResourceId> ids = [];
        for (int index = 0; index < all.Length; index++)
        {
            RegisteredMarker marker = all[index] ?? throw new ArgumentNullException(nameof(retired), "A marker is null.");
            if (marker.Lineage.Shard != shard || marker.Lineage.LineageToken != all[0].Lineage.LineageToken)
            {
                throw new ArgumentException("Every marker must be on this shard and one lineage token.", nameof(retired));
            }

            if (index > 0 && marker.Lineage.Generation <= all[index - 1].Lineage.Generation)
            {
                throw new ArgumentException("Expected at most one marker per generation, oldest first.", nameof(retired));
            }

            if (!ids.Add(marker.Marker.Id))
            {
                throw new ArgumentException("A marker id is never reused.", nameof(retired));
            }
        }

        Shard = shard;
        Current = current;
        Retired = Array.AsReadOnly(copy);
    }

    /// <summary>Gets the shard.</summary>
    public ShardAlias Shard { get; }

    /// <summary>Gets the current marker, or <see langword="null"/> when none is registered.</summary>
    public RegisteredMarker? Current { get; }

    /// <summary>Gets the retired markers, oldest first; kept forever.</summary>
    public IReadOnlyList<RegisteredMarker> Retired { get; }

    /// <summary>
    /// Returns whether the reserved-id activation check exempts <paramref name="identity"/>: it is exactly the current
    /// or a retired marker of this shard, with the same resource type and an ordinally equal id. A case variant, another
    /// shard's marker or an unregistered marker is never exempt.
    /// </summary>
    /// <param name="identity">An identity in the reserved root found on the shard.</param>
    /// <returns><see langword="true"/> only for a registered marker of this shard.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> is <see langword="null"/>.</exception>
    public bool Exempts(QualifiedIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return Current?.Marker == identity || Retired.Any(marker => marker.Marker == identity);
    }
}
