namespace Ignixa.Federation.Core.Evidence;

/// <summary>The subject an evidence chain records, which also fixes its <see cref="EvidenceStream"/>.</summary>
/// <remarks>The text form in the chain frame is <c>assignment</c>, <c>identity</c> or <c>ledger</c>.</remarks>
internal enum EvidenceChainKind
{
    /// <summary>One placement key's assignment, in the placement stream.</summary>
    Assignment = 1,

    /// <summary>One exact identity's reservation and lifecycle, in the placement stream.</summary>
    Identity = 2,

    /// <summary>One idempotency-ledger key, in the ledger stream.</summary>
    Ledger = 3,
}
