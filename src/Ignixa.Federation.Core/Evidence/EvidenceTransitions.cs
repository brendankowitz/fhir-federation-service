namespace Ignixa.Federation.Core.Evidence;

/// <summary>
/// The closed set of transition names an <see cref="EvidenceRecord"/> may carry, per <see cref="EvidenceStream"/>.
/// </summary>
/// <remarks>
/// Names are case-sensitive and written to the canonical body as is. A transition is identified by name, never by its
/// sequence number alone.
/// </remarks>
public static class EvidenceTransitions
{
    /// <summary>Placement: an assignment was made. Exempt from the genesis rule: an assignment may move to a new epoch.</summary>
    public const string Assigned = "Assigned";

    /// <summary>
    /// Placement: an identity was reserved. Genesis only: <see cref="EvidenceDraft"/> refuses it at any sequence but 1.
    /// </summary>
    public const string Reserved = "Reserved";

    /// <summary>
    /// Placement: census onboarding registered an existing, already-stored identity (#169, Addendum 12). Genesis only:
    /// <see cref="EvidenceDraft"/> refuses it at any sequence but 1. The identity enters the catalog as Committed,
    /// without a sentinel, owned by the reservation owner derived from its census ledger chunk, and never establishes a
    /// create pair. Its facts (the census evidence blob, its hash and origin activation) are contract only until the
    /// census codec writes them.
    /// </summary>
    public const string Registered = "Registered";

    /// <summary>
    /// Placement: a reserved identity was committed. Never at genesis: <see cref="EvidenceDraft"/> refuses it at sequence 1.
    /// </summary>
    public const string Committed = "Committed";

    /// <summary>Placement: an identity was retired (next sequence; never at genesis).</summary>
    public const string Retired = "Retired";

    /// <summary>
    /// Placement: census evidence showed a committed identity deleted outside the federation (next sequence; never at
    /// genesis). The identity keeps its original reservation owner; the caller supplies a reference to the census evidence.
    /// </summary>
    public const string Quarantined = "Quarantined";

    /// <summary>
    /// Placement: the fenced, audited operator procedure cleared a quarantine (next sequence; never at genesis). It
    /// requires operator attribution, an audited attestation reference and facts naming the state the identity returns
    /// to, Committed or Retired. It carries no create or delete proof.
    /// </summary>
    public const string QuarantineCleared = "QuarantineCleared";

    /// <summary>Ledger: the key was claimed (sequence 1).</summary>
    public const string Claimed = "Claimed";

    /// <summary>
    /// Ledger: the claim-facts envelope record, sequence 1 on its own chain. It is the only record that carries a
    /// body, the sealed <see cref="EvidenceDraft.Payload"/>; the <see cref="Claimed"/> record binds it by the SHA-256
    /// of its canonical payload (<see cref="ProtectedPayload.ComputePayloadHash"/>).
    /// </summary>
    public const string ClaimFacts = "ClaimFacts";

    /// <summary>Ledger: the single send was durably authorised (sequence 2).</summary>
    public const string Dispatched = "Dispatched";

    /// <summary>
    /// Ledger: the terminal of a census claim (#169, Addendum 12). A census claim is administered, never dispatched.
    /// <see cref="EvidenceDraft"/> accepts it at sequence 2 only, which does not fix its predecessor's transition; freeze
    /// (<see cref="Ledger.AdministeredClaims.AgreeAtFreeze"/>) requires it directly after its chain's census
    /// <see cref="Claimed"/> in the same unit, with nothing after it in that unit. Across units nothing refuses a later
    /// record at append yet: no provider can continue the chain, since <see cref="Ledger.LedgerRecord.Restore"/> restores
    /// a <see cref="Claimed"/> head only and <see cref="Placement.DispatchState.Restore"/> refuses this one, and the unit
    /// rebuild (<see cref="Ledger.ClaimEvidence.RebuildUnit"/>) refuses every Administered member and every census claim,
    /// and accepts no ledger record past genesis, so it never accepts an Administered whatever its predecessor, nor any
    /// record after one, until census rebuilds (Part 2). It is not a dispatch state.
    /// </summary>
    public const string Administered = "Administered";

    /// <summary>Ledger: the outcome was recorded (sequence 3).</summary>
    public const string Completed = "Completed";

    /// <summary>Ledger: the outcome after a possible send is unknown (sequence 3).</summary>
    public const string Unknown = "Unknown";

    /// <summary>
    /// Ledger: a proven resolution of <see cref="Unknown"/>. It appends after the <see cref="Unknown"/> record on
    /// that ledger chain, possibly after intervening audit records. Readers must not infer meaning from the sequence
    /// number alone; it never overwrites the <see cref="Unknown"/> link.
    /// </summary>
    public const string Resolved = "Resolved";

    /// <summary>Determines whether <paramref name="transition"/> is a known transition of <paramref name="stream"/>.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="transition">The transition name, compared ordinally.</param>
    /// <returns><see langword="true"/> when the transition belongs to the stream.</returns>
    public static bool IsKnown(EvidenceStream stream, string? transition) => stream switch
    {
        EvidenceStream.Placement => transition is Assigned or Reserved or Registered or Committed or Retired or Quarantined or QuarantineCleared,
        EvidenceStream.Ledger => transition is ClaimFacts or Claimed or Administered or Dispatched or Completed or Unknown or Resolved,
        _ => false,
    };
}
