using Ignixa.Federation.Core.Evidence;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

public sealed class EvidenceTransitionsTests
{
    [Theory]
    [InlineData(EvidenceTransitions.Quarantined)]
    [InlineData(EvidenceTransitions.QuarantineCleared)]
    public void QuarantineTransitions_BelongToThePlacementStreamOnly(string transition)
    {
        EvidenceTransitions.IsKnown(EvidenceStream.Placement, transition).ShouldBeTrue();
        EvidenceTransitions.IsKnown(EvidenceStream.Ledger, transition).ShouldBeFalse();
    }

    [Fact]
    public void QuarantineTransitionNames_ArePinned_BecauseTheyAreWrittenToTheCanonicalBody()
    {
        EvidenceTransitions.Quarantined.ShouldBe("Quarantined");
        EvidenceTransitions.QuarantineCleared.ShouldBe("QuarantineCleared");
    }

    [Theory]
    [InlineData("quarantined")]
    [InlineData("QUARANTINECLEARED")]
    [InlineData("Quarantine")]
    [InlineData("Cleared")]
    [InlineData(null)]
    public void PlacementStream_RefusesAnyOtherSpelling(string? transition)
    {
        EvidenceTransitions.IsKnown(EvidenceStream.Placement, transition).ShouldBeFalse();
    }
}
