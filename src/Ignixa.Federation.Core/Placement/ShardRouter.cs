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
/// An exact identity row is trusted only once it agrees with its own stored key's assignment: one assignment, on a
/// registered shard, naming the row's shard and epoch. Every row a decision reads (the replace or delete identity, and
/// a create's requested and owner destinations) is checked this way before its state, its key or its occupancy can
/// produce a request conflict, so inconsistent persisted rows fail closed (503) and never surface as 409 or 410.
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
    /// Why the rows at an exact create destination cannot be trusted (503): they are duplicated, or the one row there
    /// disagrees with its own key's assignment. <see langword="null"/> when the destination is free or its row is trusted.
    /// </summary>
    private Reject? UntrustedDestination(QualifiedIdentity destination, RoutingSnapshot snapshot)
    {
        List<IdentityRecord> rows = RowsFor(destination, snapshot);
        return rows.Count switch
        {
            0 => null,
            > 1 => Rejected(PlacementRejectReason.AmbiguousIdentity),
            _ => RouteOf(rows[0], snapshot) as Reject,
        };
    }

    /// <summary>
    /// Refuses a create whose exact destination identity is already held, live or retired. An untrusted destination
    /// fails closed first, so a held row only yields <see cref="PlacementRejectReason.Occupied"/> or
    /// <see cref="PlacementRejectReason.Retired"/> once it agrees with its own key's assignment.
    /// </summary>
    private Reject? DestinationConflict(QualifiedIdentity destination, RoutingSnapshot snapshot)
    {
        if (UntrustedDestination(destination, snapshot) is { } untrusted)
        {
            return untrusted;
        }

        IdentityRecord? held = RowsFor(destination, snapshot).SingleOrDefault();
        return held is null
            ? null
            : Rejected(held.State == IdentityState.Retired ? PlacementRejectReason.Retired : PlacementRejectReason.Occupied);
    }

    /// <summary>
    /// The <see cref="Target"/> an exact identity row's own stored key assigns it, or why the row cannot be trusted:
    /// its key has no single assignment on a registered shard, or that assignment names another shard or epoch.
    /// </summary>
    /// <remarks>
    /// Every reason returned here is persisted inconsistency (503). Callers check a row with this before its state, its
    /// key or its occupancy can produce a request conflict, so inconsistent rows never surface as 409.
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
            return Rejected(PlacementRejectReason.UnknownShard);
        }

        List<IdentityRecord> rows = RowsFor(identity, snapshot);
        if (rows.Count != 1)
        {
            return Rejected(rows.Count == 0 ? PlacementRejectReason.MissingIdentity : PlacementRejectReason.AmbiguousIdentity);
        }

        // Trust the row before its state or key can produce a request conflict.
        IdentityRecord row = rows[0];
        PlacementDecision route = RouteOf(row, snapshot);
        if (route is Reject)
        {
            return route;
        }

        switch (row.State)
        {
            case IdentityState.Reserved:
                return Rejected(PlacementRejectReason.Occupied);
            case IdentityState.Retired:
                return Rejected(PlacementRejectReason.Retired);
        }

        // Only the stored key's assignment is consulted; a changed key never reaches a new mapping.
        return replacementKey is not null && replacementKey != row.PlacementKey
            ? Rejected(PlacementRejectReason.KeyChanged)
            : route;
    }

    private PlacementDecision ResolveCreate(CreatePlacement create, RoutingSnapshot snapshot)
    {
        QualifiedIdentity? requested = null;
        if (create.RequestedShard is { } shard)
        {
            if (!IsKnown(shard))
            {
                return Rejected(PlacementRejectReason.UnknownShard);
            }

            requested = new QualifiedIdentity(shard, create.Type, create.Id);
        }

        List<Assignment> assignments = AssignmentsFor(create.Key, snapshot);
        if (assignments.Count > 1)
        {
            return Rejected(PlacementRejectReason.AmbiguousAssignment);
        }

        // Judge a row already at the requested destination first, so its inconsistency is never masked by a 409.
        if (requested is not null && UntrustedDestination(requested, snapshot) is { } untrusted)
        {
            return untrusted;
        }

        if (assignments.Count == 0)
        {
            // A new key: refuse a held destination now; otherwise admission must claim before anything is sent.
            return (requested is null ? null : DestinationConflict(requested, snapshot))
                ?? Rejected(PlacementRejectReason.Unassigned);
        }

        Assignment assignment = assignments[0];
        if (!IsKnown(assignment.ShardAlias))
        {
            return Rejected(PlacementRejectReason.UnknownShard);
        }

        if (requested is not null && requested.ShardAlias != assignment.ShardAlias)
        {
            return Rejected(PlacementRejectReason.ShardMismatch);
        }

        return (PlacementDecision?)DestinationConflict(new QualifiedIdentity(assignment.ShardAlias, create.Type, create.Id), snapshot)
            ?? new Target(assignment.ShardAlias, snapshot.Generation, assignment.PlacementEpoch);
    }
}
