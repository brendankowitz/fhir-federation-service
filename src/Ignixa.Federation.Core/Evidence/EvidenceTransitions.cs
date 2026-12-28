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
    /// <summary>Placement: an assignment was made, at sequence 1 in A2.</summary>
    public const string Assigned = "Assigned";

    /// <summary>Placement: an identity was reserved (sequence 1).</summary>
    public const string Reserved = "Reserved";

    /// <summary>Placement: a reserved identity was committed (sequence 2).</summary>
    public const string Committed = "Committed";

    /// <summary>Placement: an identity was retired (next sequence).</summary>
    public const string Retired = "Retired";

    /// <summary>
    /// Placement: census evidence showed a committed identity deleted outside the federation (next sequence). The
    /// identity keeps its original reservation owner; the caller supplies a reference to the census evidence.
    /// </summary>
    public const string Quarantined = "Quarantined";

    /// <summary>
    /// Placement: the fenced, audited operator procedure cleared a quarantine (next sequence). It requires operator
    /// attribution, an audited attestation reference and facts naming the state the identity returns to, Committed or
    /// Retired. It carries no create or delete proof.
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
        EvidenceStream.Placement => transition is Assigned or Reserved or Committed or Retired or Quarantined or QuarantineCleared,
        EvidenceStream.Ledger => transition is ClaimFacts or Claimed or Dispatched or Completed or Unknown or Resolved,
        _ => false,
    };
}
