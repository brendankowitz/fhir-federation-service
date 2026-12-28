using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Evidence.EvidenceRecordCodecTests;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>The seal's canonical bytes (<see cref="CommitSeal.Encode"/>) and its strict decoder.</summary>
/// <remarks>
/// The known-answer vector is evidence format version 1, a stable candidate (see <see cref="EvidenceFormat"/>): until the
/// final freeze it changes only by an explicit design ruling with an updated vector and an impact assessment, and it is
/// immutable after it.
/// </remarks>
public sealed class CommitSealCodecTests
{
    // KAT (changes only by an explicit v1 ruling): the seal of EvidenceManifestCodecTests' known-answer manifest, whose two
    // placement members take versions 7 and 8.
    private const string Kat =
        """{"formatVersion":1,"attemptId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","activationId":"bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb","manifest":{"name":"attempts/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/manifest.json","contentHash":"58a79a7f6f76c9b35965466f39801ea2c7d079ee0413dfd2e22f750299a74c60"},"range":{"first":7,"count":2},"mutations":["attempts/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/placement/eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee/0000000003.json","attempts/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/placement/eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee/0000000004.json"]}""";

    private const string KatHash = "481404379b694542170bacc0aa9ac8b07ffdf7fc62a1dced79189093f008d1e1";

    private static readonly Guid Attempt = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid Activation = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly string Binding = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));

    [Fact]
    public void Encode_WritesTheKnownAnswer()
    {
        byte[] bytes = KatSeal().Encode();

        Encoding.UTF8.GetString(bytes).ShouldBe(Kat);
        Hash(bytes).ShouldBe(KatHash);
    }

    [Fact]
    public void Decode_ReadsTheKnownAnswer_BackIntoTheSealItsManifestDerives()
    {
        (EvidenceManifest manifest, ManifestReceipt receipt) = KatManifest();

        CommitSeal decoded = CommitSeal.Decode(Encoding.UTF8.GetBytes(Kat), manifest, receipt);

        decoded.ShouldBe(KatSeal());
        decoded.Range.ShouldBe(new VersionRange(Activation, 7, 2));
        decoded.Mutations.Select(m => m.ContentHash).ShouldBe([new string('3', 64), new string('4', 64)]);
    }

    [Fact]
    public void TwoSealsOfOneAttempt_AreByteIdentical()
    {
        (EvidenceManifest manifest, ManifestReceipt receipt) = KatManifest();
        byte[] manifestBytes = manifest.Encode();
        EvidenceManifest reread = EvidenceManifest.Decode(manifestBytes, receipt);

        byte[] first = new CommitSeal(manifest, receipt, new VersionRange(Activation, 7, 2)).Encode();
        byte[] second = new CommitSeal(reread, new ManifestReceipt(Attempt, Hash(manifestBytes)), new VersionRange(Activation, 7, 2)).Encode();

        second.ShouldBe(first);
    }

    [Fact]
    public void ALedgerOnlySeal_HasAnEmptyRangeAndNoMutations_AndRoundTrips()
    {
        var manifest = new EvidenceManifest(
            Attempt,
            Activation,
            Binding,
            [new ManifestMember(new EvidenceReceipt($"attempts/{Attempt:D}/ledger/{new string('d', 64)}/0000000001.json", new string('1', 64)), null)],
            [PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Ledger, new string('1', 64), "lineage-1")],
            []);
        byte[] manifestBytes = manifest.Encode();
        var receipt = new ManifestReceipt(Attempt, Hash(manifestBytes));
        var seal = new CommitSeal(manifest, receipt, VersionRange.Empty(Activation));

        byte[] bytes = seal.Encode();

        Encoding.UTF8.GetString(bytes).ShouldEndWith("\"range\":{\"count\":0},\"mutations\":[]}");
        CommitSeal.Decode(bytes, manifest, receipt).ShouldBe(seal);
    }

    [Theory]
    [MemberData(nameof(NonCanonicalSeals))]
    public void Decode_RefusesANonCanonicalSeal_OrOneItsManifestDoesNotDerive(string reason, byte[] bytes)
    {
        (EvidenceManifest manifest, ManifestReceipt receipt) = KatManifest();

        ShouldBeMalformed(() => CommitSeal.Decode(bytes, manifest, receipt), reason);
    }

    public static StoredDocumentTheoryData NonCanonicalSeals()
    {
        string third = "\"attempts/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/placement/" + new string('e', 64) + "/0000000003.json\"";
        string fourth = third.Replace("0000000003", "0000000004", StringComparison.Ordinal);
        return new()
        {
            { "a raw 0xFF byte in a mutation", StoredDocumentTheoryData.WithRawByte(Kat, "/placement/", 0xFF) },
            { "whitespace between tokens", Kat.Replace("\"range\":{", "\"range\": {", StringComparison.Ordinal) },
            { "a trailing newline", Kat + "\n" },
            { "a byte order mark", "\uFEFF" + Kat },
            { "a utc member", Kat.Replace("]}", "],\"sealedUtc\":\"2026-01-01T00:00:00.0000000Z\"}", StringComparison.Ordinal) },
            { "an unknown range member", Kat.Replace("\"count\":2}", "\"count\":2,\"last\":8}", StringComparison.Ordinal) },
            { "a duplicate member", Kat.Replace("\"formatVersion\":1,", "\"formatVersion\":1,\"formatVersion\":1,", StringComparison.Ordinal) },
            { "reordered members", Swap(Kat, "\"attemptId\":\"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa\"", "\"activationId\":\"bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb\"") },
            { "reordered range members", Kat.Replace("{\"first\":7,\"count\":2}", "{\"count\":2,\"first\":7}", StringComparison.Ordinal) },
            { "a format version from the future", Kat.Replace("\"formatVersion\":1", "\"formatVersion\":2", StringComparison.Ordinal) },
            { "another attempt", Kat.Replace("\"attemptId\":\"aaaaaaaa", "\"attemptId\":\"cccccccc", StringComparison.Ordinal) },
            { "another activation", Kat.Replace("\"activationId\":\"bbbbbbbb", "\"activationId\":\"cccccccc", StringComparison.Ordinal) },
            { "an uppercase activation", Kat.Replace("\"activationId\":\"bbbbbbbb", "\"activationId\":\"BBBBBBBB", StringComparison.Ordinal) },
            { "another manifest name", Kat.Replace("/manifest.json", "/seal.json", StringComparison.Ordinal) },
            { "another manifest hash", Kat.Replace("58a79a7f", "58a79a7e", StringComparison.Ordinal) },
            { "an escaped manifest name", Kat.Replace("/manifest.json", "/manifest\\u002ejson", StringComparison.Ordinal) },
            { "a count that is not the catalog members'", Kat.Replace("\"count\":2", "\"count\":3", StringComparison.Ordinal) },
            { "a nonempty range without a first version", Kat.Replace("\"first\":7,", string.Empty, StringComparison.Ordinal) },
            { "a first version of zero", Kat.Replace("\"first\":7", "\"first\":0", StringComparison.Ordinal) },
            { "a leading-zero first version", Kat.Replace("\"first\":7", "\"first\":07", StringComparison.Ordinal) },
            { "a fractional count", Kat.Replace("\"count\":2", "\"count\":2.0", StringComparison.Ordinal) },
            { "a count beyond int", Kat.Replace("\"count\":2", "\"count\":4294967298", StringComparison.Ordinal) },
            { "a range that runs past the counter", Kat.Replace("\"first\":7", "\"first\":9223372036854775807", StringComparison.Ordinal) },
            { "mutations out of order", Swap(Kat, third, fourth) },
            { "a missing mutation", Kat.Replace("," + fourth, string.Empty, StringComparison.Ordinal) },
            { "an extra mutation", Kat.Replace(fourth, fourth + "," + fourth, StringComparison.Ordinal) },
            { "a mutation that is not the manifest's", Kat.Replace("0000000004.json", "0000000005.json", StringComparison.Ordinal) },
            { "a null mutation", Kat.Replace(fourth, "null", StringComparison.Ordinal) },
            { "trailing bytes", Kat + "{}" },
            { "an array root", "[" + Kat + "]" },
            { "an empty document", string.Empty },
        };
    }

    [Fact]
    public void Decode_RefusesADocumentOverTheCap()
    {
        (EvidenceManifest manifest, ManifestReceipt receipt) = KatManifest();

        ShouldBeMalformed(() => CommitSeal.Decode(new byte[CommitSeal.MaxSealBytes + 1], manifest, receipt), "over the cap");
    }

    [Fact]
    public void Decode_ArgumentsThatDisagree_AreArgumentErrors_NotMalformedBytes()
    {
        (EvidenceManifest manifest, ManifestReceipt receipt) = KatManifest();
        byte[] bytes = Encoding.UTF8.GetBytes(Kat);

        Should.Throw<ArgumentNullException>(() => CommitSeal.Decode(bytes, null!, receipt));
        Should.Throw<ArgumentNullException>(() => CommitSeal.Decode(bytes, manifest, null!));
        Should.Throw<ArgumentException>(() => CommitSeal.Decode(bytes, manifest, new ManifestReceipt(Guid.NewGuid(), receipt.ContentHash)))
            .ParamName.ShouldBe("receipt");
    }

    [Fact]
    public void ASealOverOneManifest_WithAnotherManifestsReceipt_OfTheSameAttempt_IsRefusedAsAnArgumentError()
    {
        (EvidenceManifest manifest, _) = KatManifest();
        EvidenceManifest other = new(
            manifest.AttemptId,
            manifest.ActivationId,
            manifest.UnitBinding,
            [new ManifestMember(new EvidenceReceipt(manifest.Members[0].Receipt.BlobName, new string('9', 64)), null), .. manifest.Members.Skip(1)],
            manifest.AffectedKeys.Keys,
            manifest.Dependencies);
        var otherReceipt = new ManifestReceipt(Attempt, Hash(other.Encode()));
        byte[] bytes = Encoding.UTF8.GetBytes(Kat);

        Should.Throw<ArgumentException>(() => new CommitSeal(manifest, otherReceipt, new VersionRange(Activation, 7, 2)))
            .ParamName.ShouldBe("receipt");
        Should.Throw<ArgumentException>(() => CommitSeal.Decode(bytes, manifest, otherReceipt)).ParamName.ShouldBe("receipt");
    }

    private static (EvidenceManifest Manifest, ManifestReceipt Receipt) KatManifest()
    {
        EvidenceManifest manifest = EvidenceManifestCodecTests.KatManifest();
        return (manifest, new ManifestReceipt(Attempt, Hash(manifest.Encode())));
    }

    private static CommitSeal KatSeal()
    {
        (EvidenceManifest manifest, ManifestReceipt receipt) = KatManifest();
        return new CommitSeal(manifest, receipt, new VersionRange(Activation, 7, 2));
    }
}
