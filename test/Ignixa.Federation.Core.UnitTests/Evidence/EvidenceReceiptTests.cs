using Ignixa.Federation.Core.Evidence;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

public sealed class EvidenceReceiptTests
{
    private static readonly string Hash = new('a', 64);
    private const string Prefix = "attempts/abcdefab-2222-3333-4444-555555555555/";
    private static readonly string Name = $"{Prefix}ledger/{new string('b', 64)}/0000000001.json";

    [Fact]
    public void Constructor_RejectsUnscopedOrNoncanonicalAttempts()
    {
        string suffix = Name[Prefix.Length..];
        Should.Throw<ArgumentException>(() => new EvidenceReceipt(suffix, Hash));
        Should.Throw<ArgumentException>(() => new EvidenceReceipt($"attempts/{Guid.Empty:D}/{suffix}", Hash));
        Should.Throw<ArgumentException>(() => new EvidenceReceipt(Prefix.Replace('b', 'B') + suffix, Hash));
    }

    [Fact]
    public void Constructor_AcceptsAWellFormedReceipt()
    {
        var receipt = new EvidenceReceipt(Name, Hash);

        receipt.BlobName.ShouldBe(Name);
        receipt.AttemptId.ShouldBe(Guid.Parse("abcdefab-2222-3333-4444-555555555555"));
        receipt.ContentHash.ShouldBe(Hash);
    }

    [Fact]
    public void Constructor_RejectsNulls()
    {
        Should.Throw<ArgumentNullException>(() => new EvidenceReceipt(null!, Hash));
        Should.Throw<ArgumentNullException>(() => new EvidenceReceipt(Name, null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("placement/ab/0000000001.json")]
    [InlineData("other/0000000000000000000000000000000000000000000000000000000000000000/0000000001.json")]
    [InlineData("placement/0000000000000000000000000000000000000000000000000000000000000000/1.json")]
    [InlineData("placement/0000000000000000000000000000000000000000000000000000000000000000/0000000001.txt")]
    [InlineData("/placement/0000000000000000000000000000000000000000000000000000000000000000/0000000001.json")]
    [InlineData("placement/0000000000000000000000000000000000000000000000000000000000000000/0000000001.json?sig=x")]
    [InlineData("placement/0000000000000000000000000000000000000000000000000000000000000000/0000000001.json\n")]
    [InlineData("placement/AA00000000000000000000000000000000000000000000000000000000000000/0000000001.json")]
    public void Constructor_RejectsAMalformedBlobName(string name)
    {
        Should.Throw<ArgumentException>(() => new EvidenceReceipt(Prefix + name, Hash));
    }

    [Fact]
    public void Constructor_AcceptsAnyPositiveLongSequenceInItsCanonicalD10Form()
    {
        foreach (string sequence in new[] { "0000000001", "0000000042", "9999999999", "10000000000", "9223372036854775807" })
        {
            string name = $"{Prefix}placement/{new string('0', 64)}/{sequence}.json";
            new EvidenceReceipt(name, Hash).BlobName.ShouldBe(name);
        }
    }

    [Theory]
    [InlineData("0000000000")]
    [InlineData("00000000001")]
    [InlineData("000000000000000000001")]
    [InlineData("9223372036854775808")]
    [InlineData("99999999999999999999")]
    [InlineData("-000000001")]
    [InlineData("+000000001")]
    public void Constructor_RejectsANonCanonicalOrOutOfRangeSequence(string sequence)
    {
        Should.Throw<ArgumentException>(() => new EvidenceReceipt($"{Prefix}ledger/{new string('0', 64)}/{sequence}.json", Hash));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Constructor_RequiresA64CharacterLowercaseHexContentHash(string hash)
    {
        Should.Throw<ArgumentException>(() => new EvidenceReceipt(Name, hash));
        Should.Throw<ArgumentException>(() => new EvidenceReceipt(Name, new string('a', 65)));
    }

    private static readonly Guid Attempt = Guid.Parse("abcdefab-2222-3333-4444-555555555555");

    private static readonly byte[] RecordKey = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

    // ForRecord builds the name with the one formatter, and the constructor parses it back to the same fields.
    [Theory]
    [InlineData(EvidenceStream.Placement, "placement")]
    [InlineData(EvidenceStream.Ledger, "ledger")]
    public void ForRecord_RoundTripsThroughTheBlobName(EvidenceStream stream, string streamName)
    {
        string keyHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(RecordKey));

        EvidenceReceipt receipt = EvidenceReceipt.ForRecord(Attempt, stream, RecordKey, 42, Hash);

        receipt.BlobName.ShouldBe($"attempts/{Attempt:D}/{streamName}/{keyHash}/0000000042.json");
        receipt.AttemptId.ShouldBe(Attempt);
        receipt.Chain.ShouldBe($"{streamName}/{keyHash}");
        receipt.Sequence.ShouldBe(42);
        receipt.ContentHash.ShouldBe(Hash);
        var parsed = new EvidenceReceipt(receipt.BlobName, receipt.ContentHash);
        parsed.ShouldBe(receipt);
        (parsed.AttemptId, parsed.Chain, parsed.Sequence).ShouldBe((receipt.AttemptId, receipt.Chain, receipt.Sequence));
    }

    // The key is copied: changing the caller's buffer afterwards changes nothing.
    [Fact]
    public void ForRecord_CopiesTheRecordKey()
    {
        byte[] key = [.. RecordKey];
        EvidenceReceipt receipt = EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Ledger, key, 1, Hash);
        string name = receipt.BlobName;

        key[0] ^= 0xff;

        receipt.BlobName.ShouldBe(name);
        EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Ledger, RecordKey, 1, Hash).ShouldBe(receipt);
    }

    public static TheoryData<string> InvalidRecordInputs =>
        ["undefined stream", "sequence zero", "negative sequence", "empty attempt", "short hash", "uppercase hash", "31-byte key", "33-byte key", "empty key"];

    [Theory]
    [MemberData(nameof(InvalidRecordInputs))]
    public void ForRecord_RefusesAnInvalidInput(string input)
    {
        (Guid attempt, EvidenceStream stream, byte[] key, long sequence, string hash) = input switch
        {
            "undefined stream" => (Attempt, (EvidenceStream)7, RecordKey, 1L, Hash),
            "sequence zero" => (Attempt, EvidenceStream.Ledger, RecordKey, 0L, Hash),
            "negative sequence" => (Attempt, EvidenceStream.Ledger, RecordKey, -1L, Hash),
            "empty attempt" => (Guid.Empty, EvidenceStream.Ledger, RecordKey, 1L, Hash),
            "short hash" => (Attempt, EvidenceStream.Ledger, RecordKey, 1L, new string('a', 63)),
            "uppercase hash" => (Attempt, EvidenceStream.Ledger, RecordKey, 1L, new string('A', 64)),
            "31-byte key" => (Attempt, EvidenceStream.Ledger, RecordKey[..31], 1L, Hash),
            "33-byte key" => (Attempt, EvidenceStream.Ledger, [.. RecordKey, 0], 1L, Hash),
            _ => (Attempt, EvidenceStream.Ledger, Array.Empty<byte>(), 1L, Hash),
        };

        Should.Throw<ArgumentException>(() => EvidenceReceipt.ForRecord(attempt, stream, key, sequence, hash)).ShouldBeAssignableTo<ArgumentException>();
    }
}
