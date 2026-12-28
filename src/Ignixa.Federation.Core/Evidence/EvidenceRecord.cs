using System.Security.Cryptography;
using System.Text.Json;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>A validated transition bound to its frozen attempt and actual chain predecessor.</summary>
public sealed record EvidenceRecord
{
    /// <summary>
    /// The most bytes a stored record may have: 2 MiB, above the largest legal record (64 facts at their bounds plus a
    /// payload at <see cref="ProtectedPayload.MaxCiphertextBytes"/>, about 1.54 MB). <see cref="Decode"/> refuses a
    /// longer document before reading it.
    /// </summary>
    public const int MaxRecordBytes = 2 * 1024 * 1024;

    /// <summary>
    /// The fact every record of a unit carries, in both streams: the unit binding
    /// (<see cref="EvidenceManifest.ComputeUnitBinding"/>), which equals the unit's <see cref="EvidenceManifest.UnitBinding"/>.
    /// </summary>
    public const string UnitBindingFact = "unitBinding";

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

    /// <summary>
    /// Determines whether a <paramref name="stored"/> record at the path a <paramref name="candidate"/> is appended to is
    /// the same decision, so the append adopts it after a create-only conflict.
    /// </summary>
    /// <remarks>
    /// Every decoded field must be equal except <see cref="Utc"/>: attempt, stream, key, sequence, transition, full
    /// target, writing activation, predecessor hash and each fact (ordinal). A retry whose time differs is the same
    /// decision, which is why adoption compares fields and never the stored bytes, which hold the time. A payload adopts
    /// only when <see cref="ProtectedPayload.CanAdoptClaimFacts"/> permits it against the candidate's own ciphertext
    /// hash: byte-identical, never decrypted. Every record, in both streams, adopts only when both records carry a
    /// non-empty <see cref="UnitBindingFact"/>, and a ledger-stream record only when both carry each common ledger fact
    /// non-empty as well (<see cref="ClaimedFactNames.Fingerprint"/>, <see cref="ClaimedFactNames.CallerScopeHash"/>,
    /// <see cref="ClaimedFactNames.GrantDigest"/> and <see cref="ClaimedFactNames.InteractionKind"/>): one missing on
    /// both sides is still never adopted. See <see cref="IEvidenceWriter"/>.
    /// </remarks>
    /// <param name="stored">The record decoded from the blob already at the path.</param>
    /// <param name="candidate">The record being appended.</param>
    /// <returns><see langword="true"/> to adopt the stored record and its receipt; <see langword="false"/> to refuse.</returns>
    /// <exception cref="ArgumentNullException">A record is null.</exception>
    public static bool CanAdopt(EvidenceRecord stored, EvidenceRecord candidate)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(candidate);
        bool payloadAdopts = (stored.Payload, candidate.Payload) switch
        {
            (null, null) => true,
            ({ } kept, { } frozen) => ProtectedPayload.CanAdoptClaimFacts(kept, frozen, frozen.ComputePayloadHash()),
            _ => false,
        };

        // Utc is the one field left out: a retry at another time is the same decision.
        return payloadAdopts
            && HasFact(stored, UnitBindingFact) && HasFact(candidate, UnitBindingFact)
            && (stored.Stream != EvidenceStream.Ledger || (HasCommonLedgerFacts(stored) && HasCommonLedgerFacts(candidate)))
            && stored.AttemptId == candidate.AttemptId
            && string.Equals(stored.PrevHash, candidate.PrevHash, StringComparison.Ordinal)
            && stored.Stream == candidate.Stream
            && string.Equals(stored.RecordKey, candidate.RecordKey, StringComparison.Ordinal)
            && stored.Sequence == candidate.Sequence
            && string.Equals(stored.Transition, candidate.Transition, StringComparison.Ordinal)
            && stored.Target == candidate.Target
            && stored.ActivationId == candidate.ActivationId
            && stored.Facts.Count == candidate.Facts.Count
            && stored.Facts.All(f => candidate.Facts.TryGetValue(f.Key, out string? value) && string.Equals(f.Value, value, StringComparison.Ordinal));
    }

    private static bool HasCommonLedgerFacts(EvidenceRecord record) =>
        HasFact(record, ClaimedFactNames.Fingerprint)
        && HasFact(record, ClaimedFactNames.CallerScopeHash)
        && HasFact(record, ClaimedFactNames.GrantDigest)
        && HasFact(record, ClaimedFactNames.InteractionKind);

    private static bool HasFact(EvidenceRecord record, string name) =>
        record.Facts.TryGetValue(name, out string? value) && value.Length > 0;

    /// <summary>Encodes the record as its canonical bytes, whose SHA-256 is its content hash.</summary>
    /// <remarks>
    /// <para>
    /// The members, in this order: <c>formatVersion</c>, <c>attemptId</c>, <c>stream</c>, <c>recordKey</c>,
    /// <c>sequence</c>, <c>transition</c>, <c>target</c> (<c>alias</c>, <c>generation</c>, <c>placementEpoch</c>),
    /// <c>activationId</c>, <c>prevHash</c>, <c>utc</c> and <c>facts</c> (keys in ordinal order), then
    /// <c>protectedPayload</c> on the ledger <see cref="EvidenceTransitions.ClaimFacts"/> record only, as
    /// <see cref="ProtectedPayload.WriteTo"/> writes it. UTF-8 JSON with no whitespace, no escapes and no nulls; see
    /// <see cref="EvidenceFormat"/>. Version 1 is a stable candidate, changed only by an explicit design ruling with
    /// updated vectors and an impact assessment.
    /// </para>
    /// <para>The largest legal record encodes within <see cref="MaxRecordBytes"/>.</para>
    /// </remarks>
    /// <returns>The canonical bytes, owned by the caller.</returns>
    public byte[] Encode()
    {
        var writer = new CanonicalJson.Writer();
        writer.StartObject();
        writer.Property("formatVersion"u8);
        writer.Int64(EvidenceFormat.Version);
        writer.Property("attemptId"u8);
        writer.Guid(AttemptId);
        writer.Property("stream"u8);
        writer.String(EvidenceReceipt.StreamName(Stream));
        writer.Property("recordKey"u8);
        writer.String(RecordKey);
        writer.Property("sequence"u8);
        writer.Int64(Sequence);
        writer.Property("transition"u8);
        writer.String(Transition);
        writer.Property("target"u8);
        writer.StartObject();
        writer.Property("alias"u8);
        writer.String(Target.ShardAlias.Value);
        writer.Property("generation"u8);
        writer.Int64(Target.Generation);
        writer.Property("placementEpoch"u8);
        writer.Int64(Target.PlacementEpoch);
        writer.EndObject();
        writer.Property("activationId"u8);
        writer.Guid(ActivationId);
        writer.Property("prevHash"u8);
        writer.String(PrevHash);
        writer.Property("utc"u8);
        writer.Utc(Utc);
        writer.Property("facts"u8);
        writer.StartObject();
        foreach (KeyValuePair<string, string> fact in Facts.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            writer.Property(fact.Key);
            writer.String(fact.Value);
        }

        writer.EndObject();
        if (Payload is not null)
        {
            writer.Property("protectedPayload"u8);
            writer.RawValue(Payload.CanonicalBytes());
        }

        writer.EndObject();
        return writer.ToArray();
    }

    /// <summary>
    /// Decodes stored record bytes named by <paramref name="receipt"/>, accepting only the canonical bytes of a valid
    /// record at that path.
    /// </summary>
    /// <remarks>
    /// The checks, in order: the length is at most <see cref="MaxRecordBytes"/>; every byte is printable ASCII,
    /// 0x20 to 0x7E (<see cref="EvidenceFormat"/>); the SHA-256 is the receipt's content
    /// hash; each member is read by its expected name at its expected position, unescaped; the format version is one
    /// this build reads (<see cref="EvidenceFormat.EnsureReadable"/>); the record is built through the public
    /// constructors, so every invariant re-runs; its re-encoding equals the stored bytes, which refuses whitespace,
    /// another spelling of a number, GUID or time, and facts out of ordinal order; and the receipt
    /// named from the decoded attempt, stream, key and sequence is <paramref name="receipt"/>. It does not authenticate
    /// the payload; <see cref="ProtectedPayload.Open"/> does.
    /// </remarks>
    /// <param name="utf8">The stored bytes.</param>
    /// <param name="receipt">The receipt the bytes were read under.</param>
    /// <returns>The record.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="receipt"/> is null.</exception>
    /// <exception cref="InvalidDataException">
    /// The bytes are not a canonical, in-bounds record at the receipt's path with its content hash. The message is
    /// fixed and there is no inner exception, so no stored byte or position leaks.
    /// </exception>
    public static EvidenceRecord Decode(ReadOnlySpan<byte> utf8, EvidenceReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        try
        {
            CanonicalJson.Expect(utf8.Length <= MaxRecordBytes);
            CanonicalJson.ExpectPrintableAscii(utf8);
            CanonicalJson.Expect(string.Equals(
                Convert.ToHexStringLower(SHA256.HashData(utf8)), receipt.ContentHash, StringComparison.Ordinal));

            Utf8JsonReader reader = CanonicalJson.Reader(utf8);
            CanonicalJson.StartObject(ref reader);
            CanonicalJson.Property(ref reader, "formatVersion"u8);
            EvidenceFormat.EnsureReadable(checked((int)CanonicalJson.Int64(ref reader)));
            CanonicalJson.Property(ref reader, "attemptId"u8);
            Guid attemptId = CanonicalJson.Guid(ref reader);
            CanonicalJson.Property(ref reader, "stream"u8);
            EvidenceStream stream = CanonicalJson.String(ref reader) switch
            {
                "placement" => EvidenceStream.Placement,
                "ledger" => EvidenceStream.Ledger,
                _ => throw CanonicalJson.Malformed(),
            };
            CanonicalJson.Property(ref reader, "recordKey"u8);
            string recordKey = CanonicalJson.String(ref reader);
            CanonicalJson.Property(ref reader, "sequence"u8);
            long sequence = CanonicalJson.Int64(ref reader);
            CanonicalJson.Property(ref reader, "transition"u8);
            string transition = CanonicalJson.String(ref reader);
            CanonicalJson.Property(ref reader, "target"u8);
            CanonicalJson.StartObject(ref reader);
            CanonicalJson.Property(ref reader, "alias"u8);
            ShardAlias alias = ShardAlias.Parse(CanonicalJson.String(ref reader));
            CanonicalJson.Property(ref reader, "generation"u8);
            long generation = CanonicalJson.Int64(ref reader);
            CanonicalJson.Property(ref reader, "placementEpoch"u8);
            long placementEpoch = CanonicalJson.Int64(ref reader);
            CanonicalJson.EndObject(ref reader);
            CanonicalJson.Property(ref reader, "activationId"u8);
            Guid activationId = CanonicalJson.Guid(ref reader);
            CanonicalJson.Property(ref reader, "prevHash"u8);
            string prevHash = CanonicalJson.String(ref reader);
            CanonicalJson.Property(ref reader, "utc"u8);
            DateTimeOffset utc = CanonicalJson.Utc(ref reader);
            CanonicalJson.Property(ref reader, "facts"u8);
            CanonicalJson.StartObject(ref reader);
            var facts = new Dictionary<string, string>(StringComparer.Ordinal);
            while (!CanonicalJson.TryEndObject(ref reader))
            {
                string key = CanonicalJson.PropertyName(ref reader);

                // A duplicate key is refused here, and the count is bounded before the map can grow past the draft's limit.
                CanonicalJson.Expect(facts.TryAdd(key, CanonicalJson.String(ref reader)) && facts.Count <= EvidenceDraft.MaxFactCount);
            }

            ProtectedPayload? payload = null;
            if (CanonicalJson.TryProperty(ref reader, "protectedPayload"u8))
            {
                CanonicalJson.Expect(reader.Read());
                payload = ProtectedPayload.ReadFrom(ref reader);
            }

            CanonicalJson.EndObject(ref reader);
            CanonicalJson.End(ref reader);

            var record = new EvidenceRecord(
                new EvidenceDraft(
                    stream,
                    recordKey,
                    transition,
                    new Target(alias, generation, placementEpoch),
                    activationId,
                    sequence,
                    utc,
                    facts,
                    payload),
                attemptId,
                prevHash);
            CanonicalJson.Expect(record.Encode().AsSpan().SequenceEqual(utf8));
            CanonicalJson.Expect(EvidenceReceipt.ForRecord(
                attemptId, stream, Convert.FromHexString(recordKey), sequence, receipt.ContentHash) == receipt);
            return record;
        }
        catch (Exception failure) when (CanonicalJson.IsDecodeFailure(failure))
        {
            // A reader, constructor or payload message can quote a stored byte or position; none leaves this method.
            throw CanonicalJson.Malformed();
        }
    }

    /// <summary>Omits the key and facts.</summary>
    public override string ToString() => $"EvidenceRecord {{ Stream = {Stream}, Transition = {Transition}, Sequence = {Sequence} }}";
}
