using Ignixa.Federation.Core.Evidence;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>
/// Every durable evidence document carries an explicit format version, so a later version can be added while v1
/// stays readable.
/// </summary>
public sealed class EvidenceFormatTests
{
    [Fact]
    public void Writers_ProduceVersionOne()
    {
        EvidenceFormat.Version.ShouldBe(1);
    }

    [Fact]
    public void Readers_AcceptVersionOne()
    {
        Should.NotThrow(() => EvidenceFormat.EnsureReadable(1));
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public void Readers_RefuseAnUnknownVersion(int formatVersion)
    {
        Should.Throw<ArgumentException>(() => EvidenceFormat.EnsureReadable(formatVersion)).ParamName.ShouldBe("formatVersion");
    }
}
