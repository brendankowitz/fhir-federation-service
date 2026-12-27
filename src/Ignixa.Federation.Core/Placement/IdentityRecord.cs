using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>The directory row of one exact identity: its placement key, epoch, lifecycle state and reserving owner.</summary>
/// <remarks>
/// The only catalog identity in the <see cref="ReservedIdNamespace"/> root is a canonical <see cref="SentinelId"/> in
/// <see cref="IdentityState.Reserved"/>. A sentinel in any other state, a control marker, an id in the root's unassigned
/// part, or a non-canonical or case-variant form is unrepresentable, so a sentinel can never be committed or retired.
/// A provider that reads such a row reports it as inconsistent data and never builds a record from it.
/// </remarks>
/// <param name="Identity">The exact identity; in the reserved root, only a canonical sentinel.</param>
/// <param name="PlacementKey">The key the identity was placed by; a resource key must name the same type and id.</param>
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

    /// <summary>Gets the key the identity was placed by.</summary>
    public PlacementKey PlacementKey { get; } = PlacementGuard.KeyFor(PlacementKey, Identity.Type, Identity.Id, nameof(PlacementKey));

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
}
