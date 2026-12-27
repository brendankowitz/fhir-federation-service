using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>A validated transition bound to its frozen attempt and actual chain predecessor.</summary>
public sealed record EvidenceRecord
{
    /// <summary>Checks the durable shape. The unit must also verify the locked head or earlier adopted receipt.</summary>
    public EvidenceRecord(EvidenceDraft draft, Guid attemptId, string prevHash)
    {
        ArgumentNullException.ThrowIfNull(draft);
        Draft = draft;
        AttemptId = EvidenceGuard.Nonempty(attemptId, nameof(attemptId));
        PrevHash = EvidenceGuard.Sha256Hex(prevHash, nameof(prevHash));
        if ((prevHash.AsSpan().IndexOfAnyExcept('0') < 0) != (draft.Sequence == 1))
        {
            throw new ArgumentException("Only genesis has a zero predecessor hash.", nameof(prevHash));
        }
    }

    /// <summary>Gets the immutable transition with all required replay facts filled and validated.</summary>
    public EvidenceDraft Draft { get; }

    /// <summary>Gets the fresh physical unit identifier, distinct from admission and permit IDs.</summary>
    public Guid AttemptId { get; }

    /// <summary>Gets the actual predecessor's content hash, 64 zeroes exactly at sequence one.</summary>
    public string PrevHash { get; }

    /// <summary>Gets the logical stream.</summary>
    public EvidenceStream Stream => Draft.Stream;

    /// <summary>Gets the key digest.</summary>
    public string RecordKey => Draft.RecordKey;

    /// <summary>Gets the named transition.</summary>
    public string Transition => Draft.Transition;

    /// <summary>Gets the pinned destination.</summary>
    public Target Target => Draft.Target;

    /// <summary>Gets the writing activation, not necessarily the proof origin.</summary>
    public Guid ActivationId => Draft.ActivationId;

    /// <summary>Gets the logical chain position.</summary>
    public long Sequence => Draft.Sequence;

    /// <summary>Gets the original UTC decision time.</summary>
    public DateTimeOffset Utc => Draft.Utc;

    /// <summary>Gets the immutable replay facts.</summary>
    public IReadOnlyDictionary<string, string> Facts => Draft.Facts;

    /// <summary>Gets the protected body; present only on the ledger ClaimFacts record.</summary>
    public ProtectedPayload? Payload => Draft.Payload;

    /// <summary>Omits the key and facts.</summary>
    public override string ToString() => $"EvidenceRecord {{ Stream = {Stream}, Transition = {Transition}, Sequence = {Sequence} }}";
}
