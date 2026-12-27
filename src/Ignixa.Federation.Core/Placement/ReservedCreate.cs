using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The pair of rows one create reserves through <see cref="IPlacementCatalog.ReserveCreateAsync"/>: its target and its
/// sentinel, both <see cref="IdentityState.Reserved"/> under one owner, one placement key and one placement epoch.
/// </summary>
/// <remarks>
/// <para>
/// The constructor refuses any pair that breaks the pairing rule, so a provider in another assembly can return only a
/// well-formed pair. It checks the rows against each other, not against the call that reserved them: that the target
/// is the requested identity, the sentinel is the requested <see cref="SentinelId"/> and the rows are the ones the
/// unit inserted are the provider's obligations.
/// </para>
/// <para>
/// The sentinel carries its target's key whatever its kind, so a resource-keyed sentinel row carries its target's id
/// (see <see cref="IdentityRecord"/>). That id never identifies the target: a pair is identified only through the
/// admission binding's frozen sentinel map (<see cref="AdmissionBinding.Sentinels"/>), and for a resource key the
/// sentinel's key must also equal the target's, which this constructor checks for every key kind.
/// </para>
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
    /// <see cref="SentinelId.For"/> the target (another shard, type or id); or the rows' reservation owners, placement
    /// epochs or placement keys differ.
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

        if (sentinel.PlacementKey != target.PlacementKey)
        {
            throw new ArgumentException("Expected the sentinel to carry the target's placement key.", nameof(sentinel));
        }

        Target = target;
        Sentinel = sentinel;
    }

    /// <summary>Gets the create target's row, <see cref="IdentityState.Reserved"/> and outside the reserved id root.</summary>
    public IdentityRecord Target { get; }

    /// <summary>Gets the sentinel's row: the target's shard and type, a canonical sentinel id, and the target's owner, key and epoch.</summary>
    public IdentityRecord Sentinel { get; }
}
