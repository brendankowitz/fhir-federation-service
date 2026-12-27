using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Placement.Sql.Catalog;

/// <summary>A <c>[placement].[Assignment]</c> row exactly as read; untrusted until <see cref="CatalogRules.TrustAssignment"/>.</summary>
/// <param name="PlacementKeyId">The stored keyed placement-key id, 32 bytes.</param>
/// <param name="PlacementKey">The stored canonical key encoding.</param>
/// <param name="ShardAlias">The stored shard alias.</param>
/// <param name="PlacementEpoch">The stored epoch.</param>
/// <param name="Version">The stored version.</param>
internal sealed record StoredAssignment(byte[] PlacementKeyId, byte[] PlacementKey, string ShardAlias, long PlacementEpoch, long Version);

/// <summary>
/// A <c>[placement].[Identity]</c> row exactly as read, with the assignment of its own stored key and the create pair it
/// is the target of; untrusted until <see cref="CatalogRules.TrustIdentity"/>.
/// </summary>
/// <param name="IdentityKeyId">The stored keyed identity id, 32 bytes.</param>
/// <param name="ShardAlias">The stored shard alias.</param>
/// <param name="ResourceType">The stored resource type.</param>
/// <param name="ResourceId">The stored resource id.</param>
/// <param name="PlacementKeyId">The stored keyed id of the key the row was placed by.</param>
/// <param name="PlacementEpoch">The stored epoch.</param>
/// <param name="State">The stored state.</param>
/// <param name="ReservationOwner">The stored owner, 32 bytes.</param>
/// <param name="KeyAssignment">The assignment of <paramref name="PlacementKeyId"/>, or null when the join found none.</param>
/// <param name="Pair">The create pair whose target this row is, or null when there is none.</param>
internal sealed record StoredIdentity(
    byte[] IdentityKeyId,
    string ShardAlias,
    string ResourceType,
    string ResourceId,
    byte[] PlacementKeyId,
    long PlacementEpoch,
    byte State,
    byte[] ReservationOwner,
    StoredAssignment? KeyAssignment,
    StoredPair? Pair);

/// <summary>A <c>[placement].[CreatePair]</c> row exactly as read, joined by its target.</summary>
/// <param name="SentinelKeyId">The stored keyed id of the sentinel, 32 bytes.</param>
/// <param name="ExpectedOwner">
/// The stored owner supplied when both rows were reserved, 32 bytes: provisional, since the owner a pair expects is
/// derived and checked at freeze.
/// </param>
internal sealed record StoredPair(byte[] SentinelKeyId, byte[] ExpectedOwner);

/// <summary>A trusted identity row: its keyed id re-derived from its name, and its key taken from its own key's assignment.</summary>
/// <param name="KeyId">The keyed identity id, 64 lowercase hex characters.</param>
/// <param name="Record">The row.</param>
/// <param name="KeyAssignment">The assignment of the row's own stored key, which can differ from a caller's input key.</param>
/// <param name="Pair">The create pair whose target this row is, or null when there is none.</param>
internal sealed record CatalogIdentity(string KeyId, IdentityRecord Record, Assignment KeyAssignment, CatalogPair? Pair)
{
    /// <summary>Gets the assignment of <see cref="Record"/>'s key; never another key's.</summary>
    public Assignment KeyAssignment { get; } = KeyAssignment.PlacementKey == Record.PlacementKey
        ? KeyAssignment
        : throw new ArgumentException("An identity row's assignment must be its own key's.", nameof(KeyAssignment));
}

/// <summary>A trusted create pair, by its target.</summary>
/// <param name="SentinelKeyId">The keyed id of the paired sentinel, 64 lowercase hex characters.</param>
/// <param name="ExpectedOwner">The owner both rows were reserved by.</param>
internal sealed record CatalogPair(string SentinelKeyId, ReservationOwner ExpectedOwner);

/// <summary>One stored row a read consumed, as the pending-membership key that names it.</summary>
/// <param name="Class">The lock class: <see cref="PlacementLockClass.Placement"/> or <see cref="PlacementLockClass.Identity"/>.</param>
/// <param name="Keyed">The stored keyed id, 64 lowercase hex characters.</param>
internal sealed record BarrierKey(PlacementLockClass Class, string Keyed);
