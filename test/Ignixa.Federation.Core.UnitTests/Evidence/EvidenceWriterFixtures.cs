using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>
/// The evidence documents the <see cref="IEvidenceWriter"/> tests append: one attempt, one ledger record key and the
/// manifest over them. Shared by the writer contract suite and the fake store's own tests. It uses only Core's public API,
/// so a test project that links the contract suite can link this file too.
/// </summary>
internal static class EvidenceWriterFixtures
{
    internal static readonly Guid Activation = Guid.Parse("0e7d2c1b-6a59-4f48-8e37-2d1c0b9a8f76");
    internal static readonly Guid Attempt = Guid.Parse("5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d");
    internal static readonly string RecordKey = new('3', 64);

    /// <summary>A second attempt, for evidence at the same logical position as <see cref="Attempt"/>'s.</summary>
    internal static readonly Guid OtherAttempt = Guid.Parse("7b6a5948-3726-4150-9eaf-8d7c6b5a4938");

    /// <summary>The key of the placement chain the catalog members are on.</summary>
    internal static readonly string PlacementKey = new('5', 64);

    /// <summary>A ledger record at sequence 1 of <see cref="RecordKey"/>, bound to <paramref name="attempt"/> (default <see cref="Attempt"/>) as a genesis record.</summary>
    internal static EvidenceRecord Record(DateTimeOffset utc, long epoch = 7, string? without = null, Guid? attempt = null) =>
        new EvidenceDraft(
            EvidenceStream.Ledger,
            RecordKey,
            EvidenceTransitions.Claimed,
            new Target(ShardAlias.Parse("k7q2"), 3, epoch),
            Activation,
            1,
            utc,
            LedgerFacts(without)).Bind(attempt ?? Attempt, predecessor: null);

    /// <summary>
    /// A ledger <see cref="EvidenceTransitions.Dispatched"/> record at sequence 2 of <see cref="RecordKey"/>, bound to the
    /// attempt and to a predecessor receipt, or to <paramref name="predecessor"/> when given. <paramref name="change"/>
    /// names the one field that differs from the base record, or is null for the base record itself: <c>transition</c>,
    /// <c>activation</c>, <c>predecessor</c> (the predecessor's content hash), <c>alias</c>, <c>generation</c>,
    /// <c>epoch</c>, <c>extraFact</c> (one more fact), or a fact name (that fact replaced by another valid value of its shape).
    /// </summary>
    internal static EvidenceRecord LedgerSuccessor(DateTimeOffset utc, string? change = null, Guid? attempt = null)
    {
        Dictionary<string, string> facts = LedgerFacts();
        string transition = change == "transition" ? EvidenceTransitions.Completed : EvidenceTransitions.Dispatched;
        ShardAlias alias = ShardAlias.Parse(change == "alias" ? "k7q3" : "k7q2");
        long generation = change == "generation" ? 4 : 3;
        long epoch = change == "epoch" ? 8 : 7;
        Guid activation = change == "activation" ? Guid.Parse("1f2e3d4c-5b6a-4978-8695-a4b3c2d1e0f9") : Activation;
        string predecessorHash = change == "predecessor" ? new string('f', 64) : new string('e', 64);
        if (change == "extraFact")
        {
            facts["extra"] = "x";
        }
        else if (change is not (null or "transition" or "activation" or "predecessor" or "alias" or "generation" or "epoch"))
        {
            // A different value of the same shape: a different 64-hex digest, or another interaction kind.
            facts[change] = change == "interactionKind" ? "create" : new string('f', 64);
        }

        var draft = new EvidenceDraft(EvidenceStream.Ledger, RecordKey, transition, new Target(alias, generation, epoch), activation, 2, utc, facts);
        return draft.Bind(attempt ?? Attempt, EvidenceReceipt.ForRecord(attempt ?? Attempt, EvidenceStream.Ledger, Convert.FromHexString(RecordKey), 1, predecessorHash));
    }

    /// <summary>
    /// A placement-stream record of <see cref="PlacementKey"/>'s chain: Reserved at sequence 1, or Committed at sequence 2
    /// after <paramref name="predecessor"/>. Its facts are <paramref name="facts"/> when given, otherwise only the unit binding.
    /// </summary>
    internal static EvidenceRecord PlacementRecord(
        DateTimeOffset utc, long sequence = 1, EvidenceReceipt? predecessor = null, Guid? attempt = null, IReadOnlyDictionary<string, string>? facts = null) =>
        new EvidenceDraft(
            EvidenceStream.Placement,
            PlacementKey,
            sequence == 1 ? EvidenceTransitions.Reserved : EvidenceTransitions.Committed,
            new Target(ShardAlias.Parse("k7q2"), 3, 7),
            Activation,
            sequence,
            utc,
            facts ?? new Dictionary<string, string>(StringComparer.Ordinal) { [EvidenceRecord.UnitBindingFact] = new string('a', 64) })
            .Bind(attempt ?? Attempt, predecessor);

    /// <summary>A ledger <see cref="EvidenceTransitions.ClaimFacts"/> record carrying <paramref name="payload"/>.</summary>
    internal static EvidenceRecord ClaimFactsRecord(DateTimeOffset utc, ProtectedPayload payload) =>
        new(
            new EvidenceDraft(
                EvidenceStream.Ledger, RecordKey, EvidenceTransitions.ClaimFacts, new Target(ShardAlias.Parse("k7q2"), 3, 7), Activation, 1, utc,
                LedgerFacts(), payload),
            Attempt,
            new string('0', 64));

    // The common facts every ledger record carries (IEvidenceWriter: a missing or different one never adopts), plus the
    // unit binding.
    internal static Dictionary<string, string> LedgerFacts(string? without = null)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unitBinding"] = new string('a', 64),
            ["fingerprint"] = new string('b', 64),
            ["callerScopeHash"] = new string('c', 64),
            ["grantDigest"] = new string('d', 64),
            ["interactionKind"] = "update",
        };
        if (without is not null)
        {
            facts.Remove(without);
        }

        return facts;
    }

    // A payload over fixed ciphertext bytes, under key version 1 or the given one.
    internal static ProtectedPayload Payload(params byte[] ciphertext) => PayloadAt(1, ciphertext);

    internal static ProtectedPayload PayloadAt(int keyVersion, params byte[] ciphertext) =>
        ProtectedPayload.Seal(new FixedCiphertext(ciphertext), keyVersion, new byte[ciphertext.Length], []);

    /// <summary>The manifest over <see cref="Record"/>'s member (of <paramref name="attempt"/>, default <see cref="Attempt"/>), which this appends to <paramref name="writer"/> first (the member is not the manifest).</summary>
    internal static async Task<EvidenceManifest> ManifestAsync(IEvidenceWriter writer, CancellationToken cancellationToken, Guid? attempt = null)
    {
        Guid attemptId = attempt ?? Attempt;
        EvidenceReceipt member = await writer.AppendAsync(Record(DateTimeOffset.UnixEpoch, attempt: attemptId), cancellationToken);
        return new EvidenceManifest(attemptId, Activation, new string('a', 64), [new ManifestMember(member, predecessor: null)], [LockKey], []);
    }

    /// <summary>
    /// A catalog manifest: two placement mutations in order (Reserved, then Committed after it, on one chain) and a ledger
    /// member, whose records this appends to <paramref name="writer"/> first. Its seal maps the two placement members to
    /// consecutive versions.
    /// </summary>
    internal static async Task<EvidenceManifest> CatalogManifestAsync(IEvidenceWriter writer, CancellationToken cancellationToken)
    {
        EvidenceReceipt reserved = await writer.AppendAsync(PlacementRecord(DateTimeOffset.UnixEpoch), cancellationToken);
        EvidenceReceipt committed = await writer.AppendAsync(PlacementRecord(DateTimeOffset.UnixEpoch, 2, reserved), cancellationToken);
        EvidenceReceipt ledger = await writer.AppendAsync(Record(DateTimeOffset.UnixEpoch), cancellationToken);
        return new EvidenceManifest(
            Attempt,
            Activation,
            new string('a', 64),
            [new ManifestMember(reserved, null), new ManifestMember(committed, reserved), new ManifestMember(ledger, null)],
            [LockKey],
            []);
    }

    internal static PlacementLockKey LockKey =>
        PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Ledger, new string('4', 64), "federation-key-1");

    /// <summary>A lock key that sorts after the manifest fixtures' one, for a manifest that affects one more key.</summary>
    internal static PlacementLockKey OtherLockKey =>
        PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Ledger, new string('6', 64), "federation-key-1");

    private sealed class FixedCiphertext(byte[] ciphertext) : IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => [.. ciphertext];

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw new NotSupportedException();
    }
}
