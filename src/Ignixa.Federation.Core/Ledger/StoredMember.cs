using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// One member of a committed unit as storage holds it, for <see cref="ClaimEvidence.RebuildUnit"/>: the receipt the
/// manifest names and the bytes read from its blob. Nothing about the bytes is trusted until they decode against the
/// receipt.
/// </summary>
/// <param name="Receipt">The member's receipt, as the manifest names it.</param>
/// <param name="Bytes">The stored bytes of the member's blob.</param>
public sealed record StoredMember(EvidenceReceipt Receipt, ReadOnlyMemory<byte> Bytes)
{
    /// <summary>Gets the member's receipt.</summary>
    public EvidenceReceipt Receipt { get; } = Receipt ?? throw new ArgumentNullException(nameof(Receipt));

    /// <summary>Gets the stored bytes of the member's blob.</summary>
    public ReadOnlyMemory<byte> Bytes { get; } = Bytes;
}
