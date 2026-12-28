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
    [InlineData("registered")]
    [InlineData("REGISTERED")]
    [InlineData("Register")]
    [InlineData("Registered ")]
    [InlineData(null)]
    public void PlacementStream_RefusesAnyOtherSpelling(string? transition)
    {
        EvidenceTransitions.IsKnown(EvidenceStream.Placement, transition).ShouldBeFalse();
    }

    [Fact]
    public void CensusTransitionNames_ArePinned_BecauseTheyAreWrittenToTheCanonicalBody()
    {
        EvidenceTransitions.Registered.ShouldBe("Registered");
        EvidenceTransitions.Administered.ShouldBe("Administered");
    }

    [Fact]
    public void Registered_BelongsToThePlacementStreamOnly()
    {
        EvidenceTransitions.IsKnown(EvidenceStream.Placement, EvidenceTransitions.Registered).ShouldBeTrue();
        EvidenceTransitions.IsKnown(EvidenceStream.Ledger, EvidenceTransitions.Registered).ShouldBeFalse();
    }

    [Fact]
    public void Administered_BelongsToTheLedgerStreamOnly()
    {
        EvidenceTransitions.IsKnown(EvidenceStream.Ledger, EvidenceTransitions.Administered).ShouldBeTrue();
        EvidenceTransitions.IsKnown(EvidenceStream.Placement, EvidenceTransitions.Administered).ShouldBeFalse();
    }

    [Theory]
    [InlineData("administered")]
    [InlineData("ADMINISTERED")]
    [InlineData("Administer")]
    [InlineData("Administrated")]
    [InlineData(null)]
    public void LedgerStream_RefusesAnyOtherSpelling(string? transition)
    {
        EvidenceTransitions.IsKnown(EvidenceStream.Ledger, transition).ShouldBeFalse();
    }

    [Fact]
    public void TheClosedSets_AreExactlyTheNamedTransitions()
    {
        // The whole accepted set of each stream, so a name added to one set without a decision here fails.
        string[] all =
        [
            EvidenceTransitions.Assigned, EvidenceTransitions.Reserved, EvidenceTransitions.Registered,
            EvidenceTransitions.Committed, EvidenceTransitions.Retired, EvidenceTransitions.Quarantined,
            EvidenceTransitions.QuarantineCleared, EvidenceTransitions.Claimed, EvidenceTransitions.ClaimFacts,
            EvidenceTransitions.Administered, EvidenceTransitions.Dispatched, EvidenceTransitions.Completed,
            EvidenceTransitions.Unknown, EvidenceTransitions.Resolved,
        ];

        all.Where(t => EvidenceTransitions.IsKnown(EvidenceStream.Placement, t)).ShouldBe(
        [
            "Assigned", "Reserved", "Registered", "Committed", "Retired", "Quarantined", "QuarantineCleared",
        ]);
        all.Where(t => EvidenceTransitions.IsKnown(EvidenceStream.Ledger, t)).ShouldBe(
        [
            "Claimed", "ClaimFacts", "Administered", "Dispatched", "Completed", "Unknown", "Resolved",
        ]);
    }
}
