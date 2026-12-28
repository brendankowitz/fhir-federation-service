using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// One <c>[placement].[Assignment]</c> row's full stored value, as a catalog write recorded it or as the freeze read-back
/// read it. Binary columns are lowercase hex, so two images are equal exactly when the stored bytes are.
/// </summary>
/// <param name="PlacementKeyId">The keyed placement-key id (primary key), 64 lowercase hex characters.</param>
/// <param name="PlacementKey">The canonical key encoding, lowercase hex.</param>
/// <param name="ShardAlias">The shard alias.</param>
/// <param name="PlacementEpoch">The epoch.</param>
/// <param name="Version">The version.</param>
internal sealed record AssignmentRow(string PlacementKeyId, string PlacementKey, string ShardAlias, long PlacementEpoch, long Version)
{
    /// <summary>The row a claim inserts for <paramref name="assignment"/> under its keyed id.</summary>
    /// <param name="assignment">The assignment written.</param>
    /// <param name="placementKeyId">The keyed id the write derived for the key; never re-derived here.</param>
    /// <returns>The row image.</returns>
    public static AssignmentRow Of(Assignment assignment, string placementKeyId) =>
        new(placementKeyId, assignment.PlacementKey.Value, assignment.ShardAlias.Value, assignment.PlacementEpoch, assignment.Version);
}

/// <summary>
/// One <c>[placement].[Identity]</c> row's full stored value, as a catalog write recorded it or as the freeze read-back
/// read it. Binary columns are lowercase hex.
/// </summary>
/// <param name="IdentityKeyId">The keyed identity id (primary key), 64 lowercase hex characters.</param>
/// <param name="ShardAlias">The shard alias.</param>
/// <param name="ResourceType">The resource type.</param>
/// <param name="ResourceId">The resource id.</param>
/// <param name="PlacementKeyId">The keyed id of the row's placement key, 64 lowercase hex characters.</param>
/// <param name="PlacementEpoch">The epoch.</param>
/// <param name="State">The stored state byte.</param>
/// <param name="ReservationOwner">The owner, 64 lowercase hex characters.</param>
internal sealed record IdentityRow(
    string IdentityKeyId,
    string ShardAlias,
    string ResourceType,
    string ResourceId,
    string PlacementKeyId,
    long PlacementEpoch,
    byte State,
    string ReservationOwner)
{
    /// <summary>The row a write leaves for <paramref name="record"/> under the keyed ids it derived.</summary>
    /// <param name="record">The identity row as written.</param>
    /// <param name="identityKeyId">The keyed id the write derived for the identity; never re-derived here.</param>
    /// <param name="placementKeyId">The keyed id the write derived for the row's key; never re-derived here.</param>
    /// <returns>The row image.</returns>
    public static IdentityRow Of(IdentityRecord record, string identityKeyId, string placementKeyId) => new(
        identityKeyId,
        record.Identity.ShardAlias.Value,
        record.Identity.Type.Value,
        record.Identity.Id.Value,
        placementKeyId,
        record.PlacementEpoch,
        (byte)record.State,
        record.ReservationOwner.Value);
}

/// <summary>One <c>[placement].[CreatePair]</c> row's full stored value. Binary columns are lowercase hex.</summary>
/// <param name="TargetKeyId">The target's keyed identity id (primary key).</param>
/// <param name="SentinelKeyId">The sentinel's keyed identity id.</param>
/// <param name="ExpectedOwner">The owner the pair expects.</param>
internal sealed record PairRow(string TargetKeyId, string SentinelKeyId, string ExpectedOwner);

/// <summary>Catalog row images of every kind: what a unit's writes recorded, or what the read-back found.</summary>
/// <param name="Assignments">Assignment rows.</param>
/// <param name="Identities">Identity rows.</param>
/// <param name="Pairs">Create pair rows.</param>
internal sealed record CatalogRowSet(IReadOnlyList<AssignmentRow> Assignments, IReadOnlyList<IdentityRow> Identities, IReadOnlyList<PairRow> Pairs)
{
    /// <summary>Gets the set with no rows.</summary>
    public static CatalogRowSet Empty { get; } = new([], [], []);

    /// <summary>Gets the number of rows of every kind.</summary>
    public int Count => Assignments.Count + Identities.Count + Pairs.Count;

    /// <summary>Concatenates sets in order, keeping duplicates: a row written twice stays twice.</summary>
    /// <param name="sets">The sets.</param>
    /// <returns>Every row of every set.</returns>
    public static CatalogRowSet Concat(IEnumerable<CatalogRowSet> sets)
    {
        CatalogRowSet[] all = [.. sets];
        return new([.. all.SelectMany(s => s.Assignments)], [.. all.SelectMany(s => s.Identities)], [.. all.SelectMany(s => s.Pairs)]);
    }
}
