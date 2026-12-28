using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>The subject an evidence chain records, which also fixes its <see cref="EvidenceStream"/>.</summary>
/// <remarks>
/// The text form in the chain frame is <c>assignment</c>, <c>identity</c>, <c>ledger</c> or <c>claimFacts</c>. It is public because
/// <see cref="Placement.PlacementFrame.Chain"/> takes it, so a provider can build the chain frames of its own evidence.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never a valid chain kind.")]
public enum EvidenceChainKind
{
    /// <summary>One placement key's assignment, in the placement stream.</summary>
    Assignment = 1,

    /// <summary>One exact identity's reservation and lifecycle, in the placement stream.</summary>
    Identity = 2,

    /// <summary>One idempotency-ledger key, in the ledger stream.</summary>
    Ledger = 3,

    /// <summary>
    /// The protected claim facts of one idempotency-ledger key, in the ledger stream: a chain of its own over the same
    /// ledger frame, holding the single <see cref="EvidenceTransitions.ClaimFacts"/> record at sequence 1.
    /// </summary>
    ClaimFacts = 4,
}
