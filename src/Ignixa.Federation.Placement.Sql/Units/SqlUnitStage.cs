namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// The step of <see cref="SqlPlacementUnitOfWork.CommitAsync"/> that refused a unit before COMMIT, recorded in
/// <see cref="SqlPlacementUnitOfWork.RefusedAt"/>. Every such refusal is the same payload-free 503 (or the draft match's
/// <see cref="ArgumentException"/>), so this tells them apart: above all, the catalog commit refusal from every failure
/// before it.
/// </summary>
internal enum SqlUnitStage
{
    /// <summary>
    /// Freeze: a catalog row the unit wrote did not read back exactly as the catalog recorded it (a differing field, or a
    /// missing, extra or duplicate row), a row was written twice in the unit, or the recorded writes are not exactly what
    /// the unit's Placement-stream changes say it wrote (A3.3c-2b). Also a failure of the read itself.
    /// </summary>
    CatalogReadBack,

    /// <summary>
    /// Freeze: the newly reserved create pairs did not equal, as whole pairs, the pairs the unit's winning claims owe: a
    /// reserved pair no claim names, or a create claim whose pair was not reserved (Addendum 9 R3).
    /// </summary>
    PairMatch,

    /// <summary>
    /// Freeze: the unit's placement geneses are not exactly what the pairs its winning claims owe derive (A3.3c-2c-1,
    /// <c>PlacementCoverage.Match</c>): a standalone <c>Assigned</c>, an <c>Assigned</c> no owed pair accounts for or at an
    /// epoch other than 1, or creates under one key that disagree on its shard or epoch. Nothing is appended.
    /// </summary>
    PlacementCoverage,

    /// <summary>Freeze: an effective change was registered with no evidence (the permanent freeze guard).</summary>
    EffectiveChangeWithoutEvidence,

    /// <summary>The caller's drafts did not match the unit's registered changes.</summary>
    DraftMatch,

    /// <summary>A <c>Claimed</c> record did not name the payload hash of the <c>ClaimFacts</c> record before it.</summary>
    ClaimFactsAgreement,

    /// <summary>
    /// The census interaction kind and its <c>Administered</c> terminal did not agree in both directions: a census
    /// <c>Claimed</c> without exactly one <c>Administered</c> after it in the unit, or an <c>Administered</c> without an
    /// in-unit census <c>Claimed</c> before it (#169, Addendum 12).
    /// </summary>
    AdministeredAgreement,

    /// <summary>A chain head did not read as its position's canonical receipt, or a record did not follow its head.</summary>
    ChainHeadRead,

    /// <summary>A record or the manifest failed to append or to read back as the same decision.</summary>
    EvidenceAppend,

    /// <summary><c>[placement].[InsertAttempt]</c> failed or returned no sequence.</summary>
    AttemptInsert,

    /// <summary>The committed range does not give the seal settlement expects (<c>CommitSeal.FromCommitted</c>).</summary>
    CommittedRange,

    /// <summary>The receipts, chain heads, pending membership or the written-count check.</summary>
    Bookkeeping,

    /// <summary>
    /// The catalog commit refusal, the last staging rule; only the commit preflight runs after it. Addendum 9 R2 until
    /// A3.3c-2c-2, then the per-kind rule in its slot (<c>UnitChanges.CatalogCommitAllowed</c>).
    /// </summary>
    CatalogCommitRefusal,

    /// <summary>
    /// COMMIT was about to be sent and was not: the caller cancelled (before or after the liveness probe), or the probe
    /// found the transaction already ended. Never set once COMMIT has been sent, whose outcome is then unknown.
    /// </summary>
    CommitPreflight,
}
