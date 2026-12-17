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
