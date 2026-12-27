using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>The directory row of one exact identity: its placement key, epoch, lifecycle state and reserving owner.</summary>
/// <remarks>
/// <para>
/// The only catalog identity in the <see cref="ReservedIdNamespace"/> root is a canonical <see cref="SentinelId"/> in
/// <see cref="IdentityState.Reserved"/>. A sentinel in any other state, a control marker, an id in the root's unassigned
/// part, or a non-canonical or case-variant form is unrepresentable, so a sentinel can never leave Reserved.
/// A provider that reads such a row reports it as inconsistent data and never builds a record from it.
/// </para>
/// <para>
/// A resource key names the row's own type and id, except on a sentinel row. A sentinel row carries its target's key
/// (see <see cref="ReservedCreate"/>), so its resource key names its own type and its target's id, which is never in
/// the reserved root. A read of a sentinel row resolves its target through that key: the target is the row at the
/// sentinel's shard and type with the key's id. A provider that finds that target missing, or not carrying the same
/// key, owner and placement epoch, reports the sentinel as inconsistent data (a payload-free
/// <see cref="PlacementUnavailableException"/>).
/// </para>
/// </remarks>
/// <param name="Identity">The exact identity; in the reserved root, only a canonical sentinel.</param>
/// <param name="PlacementKey">
/// The key the identity was placed by. A resource key must name the same type and id; on a sentinel row, the same type
/// and its target's id.
/// </param>
/// <param name="PlacementEpoch">The positive epoch of the assignment the identity was placed under.</param>
/// <param name="State">The lifecycle state; always <see cref="IdentityState.Reserved"/> for a sentinel.</param>
/// <param name="ReservationOwner">The admission that reserved the identity; kept across transitions.</param>
public sealed record IdentityRecord(
    QualifiedIdentity Identity,
    PlacementKey PlacementKey,
    long PlacementEpoch,
    IdentityState State,
    ReservationOwner ReservationOwner)
{
    /// <summary>Gets the exact identity.</summary>
    public QualifiedIdentity Identity { get; } = Identity ?? throw new ArgumentNullException(nameof(Identity));

    /// <summary>Gets the key the identity was placed by; on a sentinel row, its target's key.</summary>
    public PlacementKey PlacementKey { get; } = KeyFor(PlacementKey, Identity, nameof(PlacementKey));

    /// <summary>Gets the epoch of the assignment the identity was placed under.</summary>
    public long PlacementEpoch { get; } = PlacementGuard.Positive(PlacementEpoch, nameof(PlacementEpoch));

    /// <summary>Gets the lifecycle state.</summary>
    public IdentityState State { get; } =
        !Enum.IsDefined(State) ? throw new ArgumentOutOfRangeException(nameof(State))
        : ReservedIdNamespace.IsReserved(Identity.Id)
            && !(State == IdentityState.Reserved && SentinelId.TryParse(Identity.Id.Value, out _))
            ? throw new ArgumentException(
                "An identity in the reserved root must be a canonical sentinel in the Reserved state.",
                nameof(Identity))
            : State;

    /// <summary>Gets the admission that reserved the identity.</summary>
    public ReservationOwner ReservationOwner { get; } = ReservationOwner ?? throw new ArgumentNullException(nameof(ReservationOwner));

    // A sentinel row's resource key is its target's, so it names the sentinel's type and an id outside the reserved
    // root; State refuses a sentinel that is not Reserved.
    private static PlacementKey KeyFor(PlacementKey key, QualifiedIdentity identity, string name)
    {
        if (key is not { Kind: PlacementKeyKind.Resource } || !SentinelId.TryParse(identity.Id.Value, out _))
        {
            return PlacementGuard.KeyFor(key, identity.Type, identity.Id, name);
        }

        return key.Type == identity.Type && !ReservedIdNamespace.IsReserved(key.Id!)
            ? key
            : throw new ArgumentException("A sentinel's resource placement key must name its own type and its target's id.", name);
    }
}
