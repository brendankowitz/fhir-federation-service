using System.Collections.Frozen;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>
/// One link of an evidence chain: a single named transition of a placement or ledger key, bound to the target it was
/// decided for and to the activation that wrote the record.
/// </summary>
/// <remarks>
/// The record is an immutable, validated value. It carries no bodies, raw caller or ledger keys, credentials, signed
/// URLs or free-form errors, and <see cref="ToString"/> reveals neither the key nor the facts.
/// </remarks>
/// <param name="Stream">The chain the record belongs to.</param>
/// <param name="RecordKey">The stable federation-keyed digest of the framed identity, as nonempty even-length lowercase hex.</param>
/// <param name="Transition">A transition name known to <paramref name="Stream"/>; see <see cref="EvidenceTransitions"/>.</param>
/// <param name="Target">The shard, generation and epoch the decision was made for.</param>
/// <param name="ActivationId">
/// The nonempty writing activation, always the current unit's activation for a unit-owned record. Each proof
/// reference and attributed ledger receipt in <paramref name="Facts"/> carries its own origin activation, which
/// <see cref="IPlacementUnitOfWork.CommitAsync"/> checks against the current activation and its verified lineage.
/// </param>
/// <param name="Sequence">The positive position of the record in its chain.</param>
/// <param name="PrevHash">
/// The previous receipt's content hash as 64 lowercase hex characters: 64 zeroes at sequence 1 and never otherwise.
/// That the hash matches the actual previous receipt is checked where the chain is read, not here. For a record
/// committed through a placement unit, <see cref="IPlacementUnitOfWork.CommitAsync"/> owns this value and replaces it
/// with the content hash of the predecessor's actual durable receipt before the append.
/// </param>
/// <param name="Utc">The time of the decision; its offset is zero.</param>
/// <param name="Facts">
/// The sanitized replay facts. Copied on construction into an immutable map with ordinal key comparison. At most 64
/// entries; each key is 1 to 64 characters and unique under ordinal comparison; each value is at most 2048
/// characters and never null. A violation, including two keys with the same text, is rejected rather than merged.
/// </param>
public sealed record EvidenceRecord(
    EvidenceStream Stream,
    string RecordKey,
    string Transition,
    Target Target,
    Guid ActivationId,
    long Sequence,
    string PrevHash,
    DateTimeOffset Utc,
    IReadOnlyDictionary<string, string> Facts)
{
    internal const int MaxFactCount = 64;

    internal const int MaxFactKeyLength = 64;

    internal const int MaxFactValueLength = 2048;

    /// <summary>Gets the chain the record belongs to.</summary>
    public EvidenceStream Stream { get; } = Enum.IsDefined(Stream) ? Stream : throw new ArgumentOutOfRangeException(nameof(Stream));

    /// <summary>Gets the hex digest that identifies the chain.</summary>
    public string RecordKey { get; } = EvidenceGuard.EvenLowerHex(RecordKey, nameof(RecordKey));

    /// <summary>Gets the transition name.</summary>
    public string Transition { get; } = KnownTransition(Stream, Transition);

    /// <summary>Gets the target the decision was made for.</summary>
    public Target Target { get; } = Target ?? throw new ArgumentNullException(nameof(Target));

    /// <summary>Gets the activation that wrote the record.</summary>
    public Guid ActivationId { get; } = ActivationId != Guid.Empty
        ? ActivationId
        : throw new ArgumentException("Must not be empty.", nameof(ActivationId));

    /// <summary>Gets the position of the record in its chain.</summary>
    public long Sequence { get; } = Sequence >= 1
        ? Sequence
        : throw new ArgumentOutOfRangeException(nameof(Sequence), Sequence, "Must be positive.");

    /// <summary>Gets the previous receipt's content hash; 64 zeroes exactly at sequence 1.</summary>
    public string PrevHash { get; } = Predecessor(PrevHash, Sequence);

    /// <summary>Gets the time of the decision, at a zero offset.</summary>
    public DateTimeOffset Utc { get; } = Utc.Offset == TimeSpan.Zero
        ? Utc
        : throw new ArgumentException("Must have a zero UTC offset.", nameof(Utc));

    /// <summary>Gets the immutable replay facts.</summary>
    public IReadOnlyDictionary<string, string> Facts { get; } = FreezeFacts(Facts);

    /// <summary>
    /// Determines whether another record is equal in every field. Facts compare by exact content, and so does
    /// <see cref="Utc"/>.
    /// </summary>
    /// <remarks>
    /// This is value equality for the record, not the test for adopting an existing blob after a create-only conflict;
    /// see <see cref="IEvidenceWriter"/>.
    /// </remarks>
    /// <param name="other">The record to compare.</param>
    /// <returns><see langword="true"/> when every field, including each fact, is equal.</returns>
    public bool Equals(EvidenceRecord? other) =>
        other is not null
        && Stream == other.Stream
        && RecordKey == other.RecordKey
        && Transition == other.Transition
        && Target == other.Target
        && ActivationId == other.ActivationId
        && Sequence == other.Sequence
        && PrevHash == other.PrevHash
        && Utc == other.Utc
        && Facts.Count == other.Facts.Count
        && Facts.All(f => other.Facts.TryGetValue(f.Key, out string? v) && string.Equals(f.Value, v, StringComparison.Ordinal));

    /// <summary>Returns a hash code consistent with <see cref="Equals(EvidenceRecord)"/>.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
    {
        // Facts are an unordered map, so fold them commutatively.
        int facts = 0;
        foreach (KeyValuePair<string, string> fact in Facts)
        {
            facts ^= HashCode.Combine(fact.Key, fact.Value);
        }

        return HashCode.Combine(Stream, RecordKey, Transition, Target, ActivationId, Sequence, PrevHash, HashCode.Combine(Utc, facts));
    }

    /// <summary>Returns a redacted description without the key or the facts.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"EvidenceRecord {{ Stream = {Stream}, Transition = {Transition}, Sequence = {Sequence} }}";

    private static string Predecessor(string prevHash, long sequence)
    {
        EvidenceGuard.Sha256Hex(prevHash, nameof(prevHash));
        bool genesis = prevHash.AsSpan().IndexOfAnyExcept('0') < 0;
        return genesis == (sequence == 1)
            ? prevHash
            : throw new ArgumentException("The predecessor hash is 64 zeroes at sequence 1 and never otherwise.", nameof(prevHash));
    }

    private static string KnownTransition(EvidenceStream stream, string transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        return EvidenceTransitions.IsKnown(stream, transition)
            ? transition
            : throw new ArgumentException("Unknown transition for the stream.", nameof(transition));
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

            if (!copy.TryAdd(fact.Key, fact.Value) || copy.Count > MaxFactCount)
            {
                throw new ArgumentException("Fact keys must be unique under ordinal comparison, and at most " + MaxFactCount + " are allowed.", nameof(facts));
            }
        }

        return copy.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
