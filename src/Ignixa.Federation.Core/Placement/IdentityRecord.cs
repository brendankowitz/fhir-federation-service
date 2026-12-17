namespace Ignixa.Federation.Core.Placement;

/// <summary>The directory row of one exact identity: its placement key, epoch, lifecycle state and reserving owner.</summary>
/// <param name="Identity">The exact identity.</param>
/// <param name="PlacementKey">The key the identity was placed by; a resource key must name the same type and id.</param>
/// <param name="PlacementEpoch">The positive epoch of the assignment the identity was placed under.</param>
/// <param name="State">The lifecycle state.</param>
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
    public IdentityState State { get; } = Enum.IsDefined(State) ? State : throw new ArgumentOutOfRangeException(nameof(State));

    /// <summary>Gets the admission that reserved the identity.</summary>
    public ReservationOwner ReservationOwner { get; } = ReservationOwner ?? throw new ArgumentNullException(nameof(ReservationOwner));
}
