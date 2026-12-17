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

        (ResourceType type, PlacementKey? key) = input switch
        {
            CreatePlacement create => (create.Type, create.Key),
            ReplacePlacement replace => (replace.Identity.Type, replace.Key),
            DeletePlacement delete => (delete.Identity.Type, (PlacementKey?)null),
            _ => throw new ArgumentException("Unknown placement input.", nameof(input)),
        };

        if (!_policy.TryGetRule(type, out PlacementRule rule))
        {
            return Rejected(PlacementRejectReason.UnsupportedType);
        }

        if (key is not null && key.Kind != KindOf(rule))
        {
            return Rejected(PlacementRejectReason.KeyKindMismatch);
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

    private static PlacementKeyKind KindOf(PlacementRule rule) =>
        rule == PlacementRule.Partition ? PlacementKeyKind.Partition : PlacementKeyKind.Resource;

    private static Reject Rejected(PlacementRejectReason reason) => new(reason);

    private static List<IdentityRecord> RowsFor(QualifiedIdentity identity, RoutingSnapshot snapshot) =>
        snapshot.Identities.Where(row => row.Identity == identity).ToList();

    private static List<Assignment> AssignmentsFor(PlacementKey key, RoutingSnapshot snapshot) =>
        snapshot.Assignments.Where(assignment => assignment.PlacementKey == key).ToList();

    /// <summary>Refuses a create whose exact destination identity is already held, live or retired.</summary>
    private static Reject? DestinationConflict(QualifiedIdentity destination, RoutingSnapshot snapshot)
    {
        List<IdentityRecord> rows = RowsFor(destination, snapshot);
        return rows.Count switch
        {
            0 => null,
            > 1 => Rejected(PlacementRejectReason.AmbiguousIdentity),
            _ => Rejected(rows[0].State == IdentityState.Retired ? PlacementRejectReason.Retired : PlacementRejectReason.Occupied),
        };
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

        IdentityRecord row = rows[0];
        switch (row.State)
        {
            case IdentityState.Reserved:
                return Rejected(PlacementRejectReason.Occupied);
            case IdentityState.Retired:
                return Rejected(PlacementRejectReason.Retired);
        }

        // Compare the replace key before looking up any assignment, so a changed key never consults a new mapping.
        if (replacementKey is not null && replacementKey != row.PlacementKey)
        {
            return Rejected(PlacementRejectReason.KeyChanged);
        }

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
        if (assignment.ShardAlias != identity.ShardAlias)
        {
            return Rejected(PlacementRejectReason.AssignmentShardDrift);
        }

        return row.PlacementEpoch != assignment.PlacementEpoch
            ? Rejected(PlacementRejectReason.EpochMismatch)
            : new Target(assignment.ShardAlias, snapshot.Generation, assignment.PlacementEpoch);
    }

    private PlacementDecision ResolveCreate(CreatePlacement create, RoutingSnapshot snapshot)
    {
        if (create.RequestedShard is { } requested && !IsKnown(requested))
        {
            return Rejected(PlacementRejectReason.UnknownShard);
        }

        List<Assignment> assignments = AssignmentsFor(create.Key, snapshot);
        if (assignments.Count > 1)
        {
            return Rejected(PlacementRejectReason.AmbiguousAssignment);
        }

        if (assignments.Count == 0)
        {
            // A new key: refuse a held destination now; otherwise admission must claim before anything is sent.
            return (create.RequestedShard is { } shard
                    ? DestinationConflict(new QualifiedIdentity(shard, create.Type, create.Id), snapshot)
                    : null)
                ?? Rejected(PlacementRejectReason.Unassigned);
        }

        Assignment assignment = assignments[0];
        if (!IsKnown(assignment.ShardAlias))
        {
            return Rejected(PlacementRejectReason.UnknownShard);
        }

        if (create.RequestedShard is not null && create.RequestedShard != assignment.ShardAlias)
        {
            return Rejected(PlacementRejectReason.ShardMismatch);
        }

        return (PlacementDecision?)DestinationConflict(new QualifiedIdentity(assignment.ShardAlias, create.Type, create.Id), snapshot)
            ?? new Target(assignment.ShardAlias, snapshot.Generation, assignment.PlacementEpoch);
    }
}
