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

    /// <summary>A ledger record at sequence 1 of <see cref="RecordKey"/>, bound to <see cref="Attempt"/> as a genesis record.</summary>
    internal static EvidenceRecord Record(DateTimeOffset utc, long epoch = 7, string? without = null) =>
        new EvidenceDraft(
            EvidenceStream.Ledger,
            RecordKey,
            EvidenceTransitions.Claimed,
            new Target(ShardAlias.Parse("k7q2"), 3, epoch),
            Activation,
            1,
            utc,
            LedgerFacts(without)).Bind(Attempt, predecessor: null);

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

    // A payload over fixed ciphertext bytes, under key version 1.
    internal static ProtectedPayload Payload(params byte[] ciphertext) => ProtectedPayload.Seal(new FixedCiphertext(ciphertext), 1, new byte[ciphertext.Length], []);

    /// <summary>The manifest over <see cref="Record"/>'s member, which this appends to <paramref name="writer"/> first (the member is not the manifest).</summary>
    internal static async Task<EvidenceManifest> ManifestAsync(IEvidenceWriter writer, CancellationToken cancellationToken)
    {
        EvidenceReceipt member = await writer.AppendAsync(Record(DateTimeOffset.UnixEpoch), cancellationToken);
        PlacementLockKey key = PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Ledger, new string('4', 64), "federation-key-1");
        return new EvidenceManifest(Attempt, Activation, new string('a', 64), [new ManifestMember(member, predecessor: null)], [key], []);
    }

    private sealed class FixedCiphertext(byte[] ciphertext) : IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => [.. ciphertext];

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw new NotSupportedException();
    }
}
