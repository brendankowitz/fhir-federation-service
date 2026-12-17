using Ignixa.Federation.Core.Evidence;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

public sealed class EvidenceReceiptTests
{
    private static readonly string Hash = new('a', 64);
    private static readonly string Name = $"ledger/{new string('b', 64)}/0000000001.json";

    [Fact]
    public void Constructor_AcceptsAWellFormedReceipt()
    {
        var receipt = new EvidenceReceipt(Name, Hash);

        receipt.BlobName.ShouldBe(Name);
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
        Should.Throw<ArgumentException>(() => new EvidenceReceipt(name, Hash));
    }

    [Fact]
    public void Constructor_AcceptsAnyPositiveLongSequenceInItsCanonicalD10Form()
    {
        foreach (string sequence in new[] { "0000000001", "0000000042", "9999999999", "10000000000", "9223372036854775807" })
        {
            string name = $"placement/{new string('0', 64)}/{sequence}.json";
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
        Should.Throw<ArgumentException>(() => new EvidenceReceipt($"ledger/{new string('0', 64)}/{sequence}.json", Hash));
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
}
