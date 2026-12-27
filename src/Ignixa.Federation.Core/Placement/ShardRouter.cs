using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The pure placement router (design §2 steps 1-3): routes a write only to the shard a persisted assignment names.
/// </summary>
/// <remarks>
/// <para>
/// Checks run in a fixed order and the first failure wins: the type allowlist, the input key's kind, snapshot pinning,
/// shard aliases, then the identity and assignment facts. Duplicate rows are refused as ambiguous; the router never
/// picks the first match.
/// </para>
/// <para>
/// An exact identity row is trusted only once it is the only row for its identity and agrees with its own stored key's
/// assignment: one assignment, on a registered shard, naming the row's shard and epoch. Every exact destination the
/// input reads (the replace or delete identity, and a create's requested and owner destinations) is resolved first and
/// checked this way in one pass before any state, key, occupancy or wrong-shard comparison can produce a request
/// conflict, so inconsistent persisted rows fail closed (503) and never surface as 409 or 410, whichever branch would
/// otherwise have decided. Rows at other identities are not part of the decision and are ignored.
/// </para>
/// <para>
/// Quarantine is decided next, ahead of every other request comparison: once trusted, a create whose requested or owner
/// destination holds a quarantined row is <see cref="PlacementRejectReason.Quarantined"/> (503), never
/// <see cref="PlacementRejectReason.ShardMismatch"/>, <see cref="PlacementRejectReason.Occupied"/> or
/// <see cref="PlacementRejectReason.Retired"/>; a replace or delete of a quarantined identity is the same. So the router
/// never answers 409 or 410 for a quarantined inspected row, the same rule the catalog follows.
/// </para>
/// <para>
/// Thread-safe: the router holds only the immutable registry and policy.
/// </para>
/// </remarks>
public sealed class ShardRouter : IShardRouter
{
    /// <summary>Routing generations are fixed until a move protocol exists.</summary>
    private const long CurrentGeneration = 1;

    private readonly ShardRegistry _registry;
    private readonly PlacementPolicy _policy;

    /// <summary>Initializes a new instance of the <see cref="ShardRouter"/> class.</summary>
    /// <param name="registry">The pinned shard registry.</param>
    /// <param name="policy">The placement allowlist; snapshots must be read under its version.</param>
    public ShardRouter(ShardRegistry registry, PlacementPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(policy);
        _registry = registry;
        _policy = policy;
    }

    /// <inheritdoc/>
    public PlacementDecision Resolve(PlacementInput input, RoutingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(snapshot);

        // The same pre-I/O gate admission applies before reading the catalog; repeated so no snapshot can bypass it.
        if (_policy.Screen(input) is { } screened)
        {
            return screened;
        }

        if (snapshot.Query != input
            || snapshot.RegistryVersion != _registry.Version
            || snapshot.Generation != CurrentGeneration
            || snapshot.PolicyVersion != _policy.Version)
        {
            return Rejected(PlacementRejectReason.SnapshotMismatch);
        }

        return input switch
        {
            CreatePlacement create => ResolveCreate(create, snapshot),
            ReplacePlacement replace => ResolveExisting(replace.Identity, replace.Key, snapshot),
            DeletePlacement delete => ResolveExisting(delete.Identity, replacementKey: null, snapshot),
            _ => throw new ArgumentException("Unknown placement input.", nameof(input)),
        };
    }

    private static Reject Rejected(PlacementRejectReason reason) => new(reason);

    private static List<IdentityRecord> RowsFor(QualifiedIdentity identity, RoutingSnapshot snapshot) =>
        snapshot.Identities.Where(row => row.Identity == identity).ToList();

    private static List<Assignment> AssignmentsFor(PlacementKey key, RoutingSnapshot snapshot) =>
        snapshot.Assignments.Where(assignment => assignment.PlacementKey == key).ToList();

    /// <summary>
    /// Why the rows at some exact destination cannot be trusted (503): a destination has more than one row, or its row
    /// disagrees with its own key's assignment. <see langword="null"/> when every destination is free or trusted.
    /// </summary>
    /// <param name="destinations">Every exact identity the decision reads; <see langword="null"/> entries are skipped.</param>
    /// <param name="snapshot">The snapshot holding those identities' rows.</param>
    /// <remarks>
    /// Runs before any branch can return a request conflict, so no 409 or 410 depends on which destination a branch
    /// happens to inspect.
    /// </remarks>
    private Reject? FirstUntrusted(IEnumerable<QualifiedIdentity?> destinations, RoutingSnapshot snapshot)
    {
        foreach (QualifiedIdentity destination in destinations.OfType<QualifiedIdentity>().Distinct())
        {
            List<IdentityRecord> rows = RowsFor(destination, snapshot);
            if (rows.Count > 1)
            {
                return Rejected(PlacementRejectReason.AmbiguousIdentity);
            }

            if (rows.Count == 1 && RouteOf(rows[0], snapshot) is Reject untrusted)
            {
                return untrusted;
            }
        }

        return null;
    }

    /// <summary>
    /// Refuses a create when any exact destination it reads holds a quarantined row (503, ahead of a wrong shard or an
    /// occupied destination). Called only after <see cref="FirstUntrusted"/> has cleared every destination.
    /// </summary>
    /// <param name="destinations">Every exact identity the create reads; <see langword="null"/> entries are skipped.</param>
    /// <param name="snapshot">The snapshot holding those identities' rows.</param>
    private static Reject? FirstQuarantined(IEnumerable<QualifiedIdentity?> destinations, RoutingSnapshot snapshot) =>
        destinations.OfType<QualifiedIdentity>()
            .Any(destination => RowsFor(destination, snapshot).Any(row => row.State == IdentityState.Quarantined))
            ? Rejected(PlacementRejectReason.Quarantined)
            : null;

    /// <summary>
    /// Refuses a create whose exact destination identity is already held, live, retired or quarantined. Called only after
    /// <see cref="FirstUntrusted"/> has cleared the destination, so the held row is its single, trusted row.
    /// </summary>
    private static Reject? DestinationConflict(QualifiedIdentity destination, RoutingSnapshot snapshot)
    {
        IdentityRecord? held = RowsFor(destination, snapshot).SingleOrDefault();
        return held is null
            ? null
            : Rejected(held.State switch
            {
                IdentityState.Retired => PlacementRejectReason.Retired,
                IdentityState.Quarantined => PlacementRejectReason.Quarantined,
                _ => PlacementRejectReason.Occupied,
            });
    }

    /// <summary>
    /// The <see cref="Target"/> an exact identity row's own stored key assigns it, or why the row cannot be trusted:
    /// its key has no single assignment on a registered shard, or that assignment names another shard or epoch.
    /// </summary>
    /// <remarks>
    /// Every reason returned here is persisted inconsistency (503). <see cref="FirstUntrusted"/> applies it to every
    /// destination row before any request conflict is decided, so inconsistent rows never surface as 409 or 410.
    /// </remarks>
    private PlacementDecision RouteOf(IdentityRecord row, RoutingSnapshot snapshot)
    {
        List<Assignment> assignments = AssignmentsFor(row.PlacementKey, snapshot);
        if (assignments.Count != 1)
        {
            return Rejected(assignments.Count == 0 ? PlacementRejectReason.MissingAssignment : PlacementRejectReason.AmbiguousAssignment);
        }

        Assignment assignment = assignments[0];
        if (!IsKnown(assignment.ShardAlias))
        {
            return Rejected(PlacementRejectReason.UnknownShard);
        }

        // The row says the identity lives on one shard; its key's assignment says another. Fail closed, never redirect.
        if (assignment.ShardAlias != row.Identity.ShardAlias)
        {
            return Rejected(PlacementRejectReason.AssignmentShardDrift);
        }

        return row.PlacementEpoch != assignment.PlacementEpoch
            ? Rejected(PlacementRejectReason.EpochMismatch)
            : new Target(assignment.ShardAlias, snapshot.Generation, assignment.PlacementEpoch);
    }

    private bool IsKnown(ShardAlias alias) => _registry.TryGetByAlias(alias, out _);

    private PlacementDecision ResolveExisting(QualifiedIdentity identity, PlacementKey? replacementKey, RoutingSnapshot snapshot)
    {
        if (!IsKnown(identity.ShardAlias))
        {
            // The alias came from the caller's qualified identity, not from persisted state.
            return Rejected(PlacementRejectReason.UnknownRequestedShard);
        }

        // Trust the row before its absence, state or key can produce a request conflict.
        if (FirstUntrusted([identity], snapshot) is { } untrusted)
        {
            return untrusted;
        }

        IdentityRecord? row = RowsFor(identity, snapshot).SingleOrDefault();
        if (row is null)
        {
            return Rejected(PlacementRejectReason.MissingIdentity);
        }

        switch (row.State)
        {
            case IdentityState.Reserved:
                return Rejected(PlacementRejectReason.Occupied);
            case IdentityState.Retired:
                return Rejected(PlacementRejectReason.Retired);
            case IdentityState.Quarantined:
                // Only the operator procedure clears a quarantine: unavailable, never occupied, retired or missing.
                return Rejected(PlacementRejectReason.Quarantined);
        }

        // Only the stored key's assignment is consulted; a changed key never reaches a new mapping.
        return replacementKey is not null && replacementKey != row.PlacementKey
            ? Rejected(PlacementRejectReason.KeyChanged)
            : RouteOf(row, snapshot);
    }

    private PlacementDecision ResolveCreate(CreatePlacement create, RoutingSnapshot snapshot)
    {
        QualifiedIdentity? requested = null;
        if (create.RequestedShard is { } shard)
        {
            if (!IsKnown(shard))
            {
                return Rejected(PlacementRejectReason.UnknownRequestedShard);
            }

            requested = new QualifiedIdentity(shard, create.Type, create.Id);
        }

        List<Assignment> assignments = AssignmentsFor(create.Key, snapshot);
        if (assignments.Count > 1)
        {
            return Rejected(PlacementRejectReason.AmbiguousAssignment);
        }

        Assignment? assignment = assignments.SingleOrDefault();
        if (assignment is not null && !IsKnown(assignment.ShardAlias))
        {
            return Rejected(PlacementRejectReason.UnknownShard);
        }

        QualifiedIdentity? owner = assignment is null ? null : new QualifiedIdentity(assignment.ShardAlias, create.Type, create.Id);

        // Judge both exact destinations before the request can produce a 409 or 410: a wrong requested shard must not
        // mask a drifted owner row, nor a held owner row a drifted requested one.
        if (FirstUntrusted([requested, owner], snapshot) is { } untrusted)
        {
            return untrusted;
        }

        // A quarantined destination, requested or owner, is unavailable (503) ahead of the wrong-shard and occupancy
        // conflicts, so no 409 or 410 is ever answered for a quarantined row.
        if (FirstQuarantined([requested, owner], snapshot) is { } quarantined)
        {
            return quarantined;
        }

        if (assignment is null || owner is null)
        {
            // A new key: refuse a held destination now; otherwise admission must claim before anything is sent.
            return (requested is null ? null : DestinationConflict(requested, snapshot))
                ?? Rejected(PlacementRejectReason.Unassigned);
        }

        if (requested is not null && requested != owner)
        {
            return Rejected(PlacementRejectReason.ShardMismatch);
        }

        return (PlacementDecision?)DestinationConflict(owner, snapshot)
            ?? new Target(assignment.ShardAlias, snapshot.Generation, assignment.PlacementEpoch);
    }
}
