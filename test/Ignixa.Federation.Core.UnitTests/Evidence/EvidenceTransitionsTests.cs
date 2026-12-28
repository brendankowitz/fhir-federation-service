using System.Reflection;
using Ignixa.Federation.Core.Evidence;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

public sealed class EvidenceTransitionsTests
{
    // Every declared transition constant, found by reflection, so a constant added to EvidenceTransitions without a
    // decision here fails. Each is pinned to its stored name and to the one stream that accepts it.
    private static readonly IReadOnlyDictionary<string, EvidenceStream> PinnedTransitions = new Dictionary<string, EvidenceStream>(StringComparer.Ordinal)
    {
        ["Assigned"] = EvidenceStream.Placement,
        ["Reserved"] = EvidenceStream.Placement,
        ["Registered"] = EvidenceStream.Placement,
        ["Committed"] = EvidenceStream.Placement,
        ["Retired"] = EvidenceStream.Placement,
        ["Quarantined"] = EvidenceStream.Placement,
        ["QuarantineCleared"] = EvidenceStream.Placement,
        ["Claimed"] = EvidenceStream.Ledger,
        ["ClaimFacts"] = EvidenceStream.Ledger,
        ["Administered"] = EvidenceStream.Ledger,
        ["Dispatched"] = EvidenceStream.Ledger,
        ["Completed"] = EvidenceStream.Ledger,
        ["Unknown"] = EvidenceStream.Ledger,
        ["Resolved"] = EvidenceStream.Ledger,
    };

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
        (string Field, string Value)[] declared =
        [
            .. typeof(EvidenceTransitions)
                .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (f.Name, (string)f.GetRawConstantValue()!)),
        ];

        declared.Select(d => d.Field).ShouldBe(PinnedTransitions.Keys, ignoreOrder: true);
        foreach ((string field, string value) in declared)
        {
            value.ShouldBe(field, $"{field} is written to the canonical body as its own name");
            foreach (EvidenceStream stream in Enum.GetValues<EvidenceStream>())
            {
                EvidenceTransitions.IsKnown(stream, value).ShouldBe(stream == PinnedTransitions[field], $"{field} on the {stream} stream");
            }
        }
    }
}
