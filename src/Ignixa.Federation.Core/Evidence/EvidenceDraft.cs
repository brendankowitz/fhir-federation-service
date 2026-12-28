using System.Collections.Frozen;
using System.Security.Cryptography;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>
/// Immutable transition input. Only the frozen unit can supply the physical attempt and actual predecessor.
/// </summary>
/// <remarks>
/// The record is an immutable, validated value. It carries no bodies, raw caller or ledger keys, credentials, signed
/// URLs or free-form errors, with one exception: a ledger <see cref="EvidenceTransitions.ClaimFacts"/> record carries
/// its sealed claim facts as <see cref="Payload"/>, ciphertext only. <see cref="ToString"/> reveals neither the key,
/// the facts nor the payload.
/// </remarks>
/// <param name="Stream">The chain the record belongs to.</param>
/// <param name="RecordKey">
/// The stable keyed identifier of the chain, from the framed chain identity (never activation, attempt, sequence or
/// transition), as exactly 64 lowercase hex characters.
/// </param>
/// <param name="Transition">A transition name known to <paramref name="Stream"/>; see <see cref="EvidenceTransitions"/>.</param>
/// <param name="Target">The shard, generation and epoch the decision was made for.</param>
/// <param name="ActivationId">
/// The nonempty writing activation, always the current unit's activation for a unit-owned record. Each proof
/// reference and attributed ledger receipt in <paramref name="Facts"/> carries its own origin activation, which
/// <see cref="IPlacementUnitOfWork.CommitAsync"/> checks against the current activation and its verified lineage.
/// </param>
/// <param name="Sequence">
/// The positive position of the record in its chain, legal for its transition: a placement Reserved or Registered at 1
/// only, a placement Committed, Retired, Quarantined or QuarantineCleared never at 1, a ledger Administered at 2 only
/// (see <see cref="Sequence"/>).
/// </param>
/// <param name="Utc">The time of the decision; its offset is zero.</param>
/// <param name="Facts">
/// The sanitized replay facts. Copied on construction into an immutable map with ordinal key comparison. At most 64
/// entries; each key is 1 to 64 characters and unique under ordinal comparison; each value is at most 2048
/// characters and never null. Every key and value is printable ASCII (0x20 to 0x7E) without <c>"</c> or <c>\</c>, so
/// the record's canonical bytes hold each fact exactly as given, never escaped (evidence format version 1; see
/// <see cref="EvidenceFormat"/>). A violation, including two keys with the same text, is rejected rather than merged.
/// </param>
/// <param name="Payload">
/// The sealed claim facts. Required on, and allowed only on, the <see cref="EvidenceStream.Ledger"/> stream's
/// <see cref="EvidenceTransitions.ClaimFacts"/> record, which must be at sequence 1; null for every other record.
/// </param>
public sealed record EvidenceDraft(
    EvidenceStream Stream,
    string RecordKey,
    string Transition,
    Target Target,
    Guid ActivationId,
    long Sequence,
    DateTimeOffset Utc,
    IReadOnlyDictionary<string, string> Facts,
    ProtectedPayload? Payload = null)
{
    internal const int MaxFactCount = 64;

    internal const int MaxFactKeyLength = 64;

    internal const int MaxFactValueLength = 2048;

    /// <summary>Gets the chain the record belongs to.</summary>
    public EvidenceStream Stream { get; } = Enum.IsDefined(Stream) ? Stream : throw new ArgumentOutOfRangeException(nameof(Stream));

    /// <summary>Gets the keyed record identifier that names the chain.</summary>
    /// <remarks>
    /// Exactly 64 lowercase hex characters from <see cref="IPlacementKeyProtector.ProtectRecordKey"/> over the framed
    /// chain identity. The length check does not prove provenance: providers derive the key from the frozen change's
    /// chain, or verify it against one. The chain
    /// and blob path use the SHA-256 of these bytes, which is acceptable only because the input is already keyed.
    /// </remarks>
    public string RecordKey { get; } = EvidenceGuard.Sha256Hex(RecordKey, nameof(RecordKey));

    /// <summary>Gets the transition name.</summary>
    public string Transition { get; } = KnownTransition(Stream, Transition);

    /// <summary>Gets the target the decision was made for.</summary>
    public Target Target { get; } = Target ?? throw new ArgumentNullException(nameof(Target));

    /// <summary>Gets the activation that wrote the record.</summary>
    public Guid ActivationId { get; } = ActivationId != Guid.Empty
        ? ActivationId
        : throw new ArgumentException("Must not be empty.", nameof(ActivationId));

    /// <summary>Gets the position of the record in its chain.</summary>
    /// <remarks>
    /// Positive, and legal for the transition (#169), so a stored image the rule forbids never decodes either: a
    /// placement genesis (<see cref="EvidenceTransitions.Reserved"/>, <see cref="EvidenceTransitions.Registered"/>) is
    /// sequence 1 only; <see cref="EvidenceTransitions.Committed"/>, <see cref="EvidenceTransitions.Retired"/>,
    /// <see cref="EvidenceTransitions.Quarantined"/> and <see cref="EvidenceTransitions.QuarantineCleared"/> are never
    /// sequence 1; <see cref="EvidenceTransitions.Assigned"/> is exempt, since an assignment may move to a new epoch; a
    /// ledger <see cref="EvidenceTransitions.Administered"/> is sequence 2 only, directly after its
    /// <see cref="EvidenceTransitions.Claimed"/>. The rule does not prove the predecessor's transition: the unit binds
    /// a record to its actual predecessor, and freeze checks the census binding.
    /// </remarks>
    public long Sequence { get; } = PositionRefusal(Stream, Transition, Sequence) is { } refusal
        ? throw new ArgumentOutOfRangeException(nameof(Sequence), Sequence, refusal)
        : Sequence;

    /// <summary>Gets the time of the decision, at a zero offset.</summary>
    public DateTimeOffset Utc { get; } = Utc.Offset == TimeSpan.Zero
        ? Utc
        : throw new ArgumentException("Must have a zero UTC offset.", nameof(Utc));

    /// <summary>Gets the immutable replay facts.</summary>
    public IReadOnlyDictionary<string, string> Facts { get; } = FreezeFacts(Facts);

    /// <summary>Gets the sealed claim facts of a ledger <see cref="EvidenceTransitions.ClaimFacts"/> record, otherwise null.</summary>
    /// <remarks>
    /// The claim-facts envelope is sequence 1 on its own chain, so a ledger <see cref="EvidenceTransitions.ClaimFacts"/>
    /// draft at any other sequence is refused.
    /// </remarks>
    public ProtectedPayload? Payload { get; } = GatePayload(Stream, Transition, Sequence, Payload);

    /// <summary>
    /// Binds the validated draft to the locked head or actual earlier in-unit receipt, absent only at genesis.
    /// The unit establishes canonical membership; the logical chain crosses physical attempts.
    /// </summary>
    public EvidenceRecord Bind(Guid attemptId, EvidenceReceipt? predecessor)
    {
        if (predecessor is null)
        {
            return Sequence == 1
                ? new EvidenceRecord(this, attemptId, new string('0', 64))
                : throw new ArgumentException("Missing predecessor.", nameof(predecessor));
        }

        if (predecessor.Sequence != Sequence - 1 || predecessor.Chain != EvidenceReceipt.ChainName(Stream, Convert.FromHexString(RecordKey)))
        {
            throw new ArgumentException("Receipt does not precede this position.", nameof(predecessor));
        }

        return new EvidenceRecord(this, attemptId, predecessor.ContentHash);
    }

    /// <summary>
    /// Determines whether another record is equal in every field. Facts compare by exact content, and so do
    /// <see cref="Utc"/> and the payload's key version and ciphertext bytes.
    /// </summary>
    /// <remarks>
    /// This is value equality for the record, not the test for adopting an existing blob after a create-only conflict;
    /// see <see cref="IEvidenceWriter"/>.
    /// </remarks>
    /// <param name="other">The record to compare.</param>
    /// <returns><see langword="true"/> when every field, including each fact, is equal.</returns>
    public bool Equals(EvidenceDraft? other) =>
        other is not null
        && Stream == other.Stream
        && RecordKey == other.RecordKey
        && Transition == other.Transition
        && Target == other.Target
        && ActivationId == other.ActivationId
        && Sequence == other.Sequence
        && Utc == other.Utc
        && Equals(Payload, other.Payload)
        && Facts.Count == other.Facts.Count
        && Facts.All(f => other.Facts.TryGetValue(f.Key, out string? v) && string.Equals(f.Value, v, StringComparison.Ordinal));

    /// <summary>Returns a hash code consistent with <see cref="Equals(EvidenceDraft)"/>.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
    {
        // Facts are an unordered map, so fold them commutatively.
        int facts = 0;
        foreach (KeyValuePair<string, string> fact in Facts)
        {
            facts ^= HashCode.Combine(fact.Key, fact.Value);
        }

        return HashCode.Combine(
            HashCode.Combine(Stream, RecordKey, Transition, Target, ActivationId, Sequence, Utc, facts),
            Payload);
    }

    /// <summary>Returns a redacted description without the key, the facts or the payload.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"EvidenceDraft {{ Stream = {Stream}, Transition = {Transition}, Sequence = {Sequence} }}";

    private static string KnownTransition(EvidenceStream stream, string transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        return EvidenceTransitions.IsKnown(stream, transition)
            ? transition
            : throw new ArgumentException("Unknown transition for the stream.", nameof(transition));
    }

    // Why the position is illegal for the transition, or null when it is legal. Runs after KnownTransition, so the
    // transition is one of the stream's.
    private static string? PositionRefusal(EvidenceStream stream, string transition, long sequence) => (stream, transition) switch
    {
        _ when sequence < 1 => "Must be positive.",
        (EvidenceStream.Placement, EvidenceTransitions.Reserved or EvidenceTransitions.Registered) when sequence != 1 =>
            "A placement genesis is sequence 1 only.",
        (EvidenceStream.Placement, EvidenceTransitions.Committed or EvidenceTransitions.Retired
            or EvidenceTransitions.Quarantined or EvidenceTransitions.QuarantineCleared) when sequence == 1 =>
            "This placement transition is never a chain's genesis.",
        (EvidenceStream.Ledger, EvidenceTransitions.Administered) when sequence != 2 =>
            "Administered is sequence 2 only, directly after its Claimed.",
        _ => null,
    };

    private static ProtectedPayload? GatePayload(
        EvidenceStream stream,
        string transition,
        long sequence,
        ProtectedPayload? payload)
    {
        bool claimFacts = stream == EvidenceStream.Ledger && transition == EvidenceTransitions.ClaimFacts;
        if (claimFacts && sequence != 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sequence), sequence, "The ledger ClaimFacts record is sequence 1 on its own chain.");
        }

        return (payload is not null) == claimFacts
            ? payload
            : throw new ArgumentException(
                "A payload is required on, and allowed only on, the ledger ClaimFacts record.",
                nameof(payload));
    }

    private static FrozenDictionary<string, string> FreezeFacts(IReadOnlyDictionary<string, string> facts)
    {
        ArgumentNullException.ThrowIfNull(facts, nameof(facts));
        if (facts.Count > MaxFactCount)
        {
            throw new ArgumentException($"At most {MaxFactCount} facts are allowed.", nameof(facts));
        }

        // One pass over the caller's map: validate each pair and copy it, so the frozen map is built from exactly
        // what was checked and a caller comparer that distinguishes ordinally identical keys cannot drop a fact.
        var copy = new Dictionary<string, string>(facts.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> fact in facts)
        {
            if (string.IsNullOrEmpty(fact.Key) || fact.Key.Length > MaxFactKeyLength)
            {
                throw new ArgumentException($"A fact key must be 1 to {MaxFactKeyLength} characters.", nameof(facts));
            }

            if (fact.Value is null || fact.Value.Length > MaxFactValueLength)
            {
                throw new ArgumentException($"A fact value must be non-null and at most {MaxFactValueLength} characters.", nameof(facts));
            }

            if (!CanonicalJson.IsPlainText(fact.Key) || !CanonicalJson.IsPlainText(fact.Value))
            {
                throw new ArgumentException("A fact key or value must be printable ASCII without '\"' or '\\'.", nameof(facts));
            }

            if (!copy.TryAdd(fact.Key, fact.Value) || copy.Count > MaxFactCount)
            {
                throw new ArgumentException("Fact keys must be unique under ordinal comparison, and at most " + MaxFactCount + " are allowed.", nameof(facts));
            }
        }

        return copy.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
