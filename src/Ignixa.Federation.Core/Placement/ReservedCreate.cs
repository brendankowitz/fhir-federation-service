using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The pair of rows one create reserves through <see cref="IPlacementCatalog.ReserveCreateAsync"/>: its target and its
/// sentinel, both <see cref="IdentityState.Reserved"/> under one owner and one placement epoch.
/// </summary>
/// <remarks>
/// The constructor refuses any pair that breaks the pairing rule, so a provider in another assembly can return only a
/// well-formed pair. It checks the rows against each other, not against the call that reserved them: that the target
/// is the requested identity, the sentinel is the requested <see cref="SentinelId"/> and the rows are the ones the
/// unit inserted are the provider's obligations.
/// </remarks>
public sealed record ReservedCreate
{
    /// <summary>Creates a reserved pair, for example from the two rows a provider has just inserted.</summary>
    /// <param name="target">The create target's row.</param>
    /// <param name="sentinel">The sentinel's row.</param>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> or <paramref name="sentinel"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="target"/> is in the <see cref="ReservedIdNamespace"/> root or is not
    /// <see cref="IdentityState.Reserved"/>; or <paramref name="sentinel"/>'s identity is not
    /// <see cref="SentinelId.For"/> the target (another shard, type or id); or the rows' reservation owners or placement
    /// epochs differ; or the target's key is a <see cref="PlacementKeyKind.Partition"/> key and the sentinel's key is
    /// not the same key.
    /// </exception>
    public ReservedCreate(IdentityRecord target, IdentityRecord sentinel)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(sentinel);
        if (ReservedIdNamespace.IsReserved(target.Identity.Id))
        {
            throw new ArgumentException("Expected a create target outside the reserved id root.", nameof(target));
        }

        if (target.State != IdentityState.Reserved)
        {
            throw new ArgumentException("Expected the create target to be Reserved.", nameof(target));
        }

        // IdentityRecord holds a sentinel only as Reserved, so this check also proves the sentinel row is Reserved.
        if (!SentinelId.TryParse(sentinel.Identity.Id.Value, out SentinelId? sentinelId)
            || sentinelId.For(target.Identity) != sentinel.Identity)
        {
            throw new ArgumentException("Expected the sentinel's identity to be a sentinel beside the target.", nameof(sentinel));
        }

        if (sentinel.ReservationOwner != target.ReservationOwner)
        {
            throw new ArgumentException("Expected the sentinel and the target to have the same reservation owner.", nameof(sentinel));
        }

        if (sentinel.PlacementEpoch != target.PlacementEpoch)
        {
            throw new ArgumentException("Expected the sentinel and the target to have the same placement epoch.", nameof(sentinel));
        }

        // A sentinel row can carry its target's key only when that key is a partition key: a resource key names
        // exactly the resource it places, so it can never name the sentinel's id.
        if (target.PlacementKey.Kind == PlacementKeyKind.Partition && sentinel.PlacementKey != target.PlacementKey)
        {
            throw new ArgumentException("Expected the sentinel to carry the target's partition key.", nameof(sentinel));
        }

        Target = target;
        Sentinel = sentinel;
    }

    /// <summary>Gets the create target's row, <see cref="IdentityState.Reserved"/> and outside the reserved id root.</summary>
    public IdentityRecord Target { get; }

    /// <summary>Gets the sentinel's row: the target's shard and type, a canonical sentinel id, and the target's owner and epoch.</summary>
    public IdentityRecord Sentinel { get; }
}
