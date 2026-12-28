using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>The kind of catalog write a Placement-stream change records.</summary>
internal enum CatalogWriteKind
{
    /// <summary>A claim's assignment insert (<see cref="EvidenceTransitions.Assigned"/>).</summary>
    Assignment,

    /// <summary>One of a create reservation's two identity inserts (<see cref="EvidenceTransitions.Reserved"/>).</summary>
    Reservation,

    /// <summary>An identity state transition: every other Placement-stream transition.</summary>
    Transition,
}

/// <summary>
/// What a Placement-stream change says the catalog wrote, compared as a multiset against what the catalog writes recorded.
/// The link is by content (kind and target), not by record key: a record key is keyed under another frame than the row's
/// keyed ids, and joining the two would need a protector call under F and K (#159).
/// </summary>
/// <param name="Kind">The kind of write.</param>
/// <param name="Target">The target the change pins.</param>
internal sealed record CatalogEvidence(CatalogWriteKind Kind, Target Target)
{
    /// <summary>What <paramref name="change"/>, a Placement-stream change, says the catalog wrote.</summary>
    /// <param name="change">The change.</param>
    /// <returns>Its kind and target.</returns>
    public static CatalogEvidence Of(UnitChange change) => new(
        change.Transition switch
        {
            EvidenceTransitions.Assigned => CatalogWriteKind.Assignment,
            EvidenceTransitions.Reserved => CatalogWriteKind.Reservation,
            _ => CatalogWriteKind.Transition,
        },
        change.Target);
}

/// <summary>
/// One catalog write as the catalog recorded it with its unit: every row it left, in full, under the keyed ids the write
/// itself derived, and the Placement-stream changes it registered. Building one derives nothing keyed.
/// </summary>
internal sealed class CatalogWrite
{
    // The catalog pins generation 1 (R4): every Placement-stream target it records carries it.
    private const long PinnedGeneration = 1;

    private CatalogWrite(CatalogRowSet rows, IReadOnlyList<CatalogEvidence> evidence)
    {
        Rows = rows;
        Evidence = evidence;
    }

    /// <summary>Gets every row the write left.</summary>
    public CatalogRowSet Rows { get; }

    /// <summary>Gets what the write's Placement-stream changes must say it wrote.</summary>
    public IReadOnlyList<CatalogEvidence> Evidence { get; }

    /// <summary>A claim that inserted <paramref name="assignment"/>.</summary>
    /// <param name="assignment">The assignment inserted.</param>
    /// <param name="placementKeyId">The keyed id the claim derived for the key.</param>
    /// <returns>The write: one assignment row and one <see cref="EvidenceTransitions.Assigned"/> change.</returns>
    public static CatalogWrite Claim(Assignment assignment, string placementKeyId)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        return new(
            new CatalogRowSet([AssignmentRow.Of(assignment, placementKeyId)], [], []),
            [new CatalogEvidence(CatalogWriteKind.Assignment, new Target(assignment.ShardAlias, PinnedGeneration, assignment.PlacementEpoch))]);
    }

    /// <summary>A reservation that inserted <paramref name="pair"/>'s two identity rows and its create pair row.</summary>
    /// <param name="pair">The reserved pair, as recorded with the unit.</param>
    /// <param name="ids">
    /// The keyed ids the reservation already holds from its locks: equal to <see cref="CreateEvidence.KeyIds"/> of
    /// <paramref name="pair"/>, which is never called here.
    /// </param>
    /// <returns>The write: two identity rows, one pair row and two <see cref="EvidenceTransitions.Reserved"/> changes.</returns>
    public static CatalogWrite Reserve(ReservedCreate pair, CreateKeyIds ids)
    {
        ArgumentNullException.ThrowIfNull(pair);
        ArgumentNullException.ThrowIfNull(ids);
        var reserved = new CatalogEvidence(
            CatalogWriteKind.Reservation, new Target(pair.Target.Identity.ShardAlias, PinnedGeneration, pair.Target.PlacementEpoch));
        return new(
            new CatalogRowSet(
                [],
                [IdentityRow.Of(pair.Target, ids.TargetKeyId, ids.PlacementKeyId), IdentityRow.Of(pair.Sentinel, ids.SentinelKeyId, ids.PlacementKeyId)],
                [new PairRow(ids.TargetKeyId, ids.SentinelKeyId, pair.Target.ReservationOwner.Value)]),
            [reserved, reserved]);
    }

    /// <summary>A transition that left the identity row as <paramref name="written"/>.</summary>
    /// <param name="written">The row after the transition: the expected row with the next state.</param>
    /// <param name="identityKeyId">The keyed id the transition derived for the identity.</param>
    /// <param name="placementKeyId">The keyed id it derived for the row's key.</param>
    /// <returns>The write: one identity row and one transition change.</returns>
    public static CatalogWrite Transition(IdentityRecord written, string identityKeyId, string placementKeyId)
    {
        ArgumentNullException.ThrowIfNull(written);
        return new(
            new CatalogRowSet([], [IdentityRow.Of(written, identityKeyId, placementKeyId)], []),
            [new CatalogEvidence(CatalogWriteKind.Transition, new Target(written.Identity.ShardAlias, PinnedGeneration, written.PlacementEpoch))]);
    }
}
