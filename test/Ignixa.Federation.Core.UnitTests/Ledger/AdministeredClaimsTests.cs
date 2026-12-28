using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// #169 (Astra Addendum 12): a census claim is administered, never dispatched. At freeze, before any evidence append,
/// <see cref="EvidenceTransitions.Administered"/> and the <see cref="AdministeredClaims.CensusKind"/> interaction kind
/// agree in both directions over the unit's bound drafts: every in-unit census Claimed is followed, in the same unit and
/// on its own chain, by exactly one Administered and nothing else; and every Administered follows an in-unit census
/// Claimed on its chain. A claim's kind is the one its Claimed record carries, so a Claimed without one fails closed.
/// </summary>
public sealed class AdministeredClaimsTests
{
    private static readonly Target Target = new(ShardAlias.Parse("k7q2"), 1, 3);
    private static readonly Guid Activation = Guid.NewGuid();
    private static readonly string L1 = new('1', 64);
    private static readonly string L2 = new('2', 64);
    private static readonly string Facts1 = new('3', 64);

    [Fact]
    public void CensusKind_IsPinned_BecauseItIsStoredText() =>
        AdministeredClaims.CensusKind.ShouldBe("census");

    [Fact]
    public void AnEmptyUnit_Agrees() =>
        AdministeredClaims.AgreeAtFreeze([]).ShouldBeTrue();

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    public void ADispatchableClaim_WithoutAdministered_Agrees(string kind) =>
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, kind), Ledger(L1, EvidenceTransitions.Dispatched, 2)]).ShouldBeTrue();

    [Fact]
    public void ACensusClaim_FollowedByItsAdministered_Agrees() =>
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, "census"), Administered(L1)]).ShouldBeTrue();

    [Fact]
    public void SeveralClaims_EachCensusOneAdministered_Agree()
    {
        EvidenceDraft[] unit =
        [
            Claimed(L1, "census"),
            Claimed(L2, "update"),
            Administered(L1),
            Ledger(L2, EvidenceTransitions.Dispatched, 2),
        ];

        AdministeredClaims.AgreeAtFreeze(unit).ShouldBeTrue();
    }

    [Fact]
    public void PlacementDrafts_AreNotClaims()
    {
        EvidenceDraft[] unit =
        [
            new(EvidenceStream.Placement, L2, EvidenceTransitions.Registered, Target, Activation, 1, DateTimeOffset.UnixEpoch, new Dictionary<string, string>()),
            Claimed(L1, "census"),
            Administered(L1),
        ];

        AdministeredClaims.AgreeAtFreeze(unit).ShouldBeTrue();
    }

    // Census → Administered: a census claim the unit does not administer is owed a terminal.
    [Fact]
    public void ACensusClaim_WithoutAdministered_DoesNotAgree() =>
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, "census")]).ShouldBeFalse();

    [Fact]
    public void ACensusClaim_AdministeredOnAnotherChain_DoesNotAgree() =>
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, "census"), Claimed(L2, "census"), Administered(L2)]).ShouldBeFalse();

    // Census is non-dispatchable: nothing but its one Administered follows a census Claimed. Each case keeps the complete
    // census pair and adds only the disallowed record, so the missing-terminal check cannot be what refuses it.
    [Theory]
    [InlineData(EvidenceTransitions.Dispatched)]
    [InlineData(EvidenceTransitions.Unknown)]
    [InlineData(EvidenceTransitions.Completed)]
    [InlineData(EvidenceTransitions.Resolved)]
    public void ACensusClaim_WithADispatchTransitionAfterItsAdministered_DoesNotAgree(string transition) =>
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, "census"), Administered(L1), Ledger(L1, transition, 3)]).ShouldBeFalse();

    // A dispatch record between the pair cannot be bound at a legal sequence: Administered is sequence 2 only, so it
    // cannot follow a record at 2. These drafts are built directly, with both records at 2, to reach the agreement check
    // in the order a unit's manifest would list them; Bind would refuse them before freeze.
    [Theory]
    [InlineData(EvidenceTransitions.Dispatched)]
    [InlineData(EvidenceTransitions.Unknown)]
    [InlineData(EvidenceTransitions.Completed)]
    [InlineData(EvidenceTransitions.Resolved)]
    public void ACensusClaim_WithADispatchTransitionBetweenItAndItsAdministered_DoesNotAgree(string transition) =>
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, "census"), Ledger(L1, transition, 2), Administered(L1)]).ShouldBeFalse();

    [Fact]
    public void ACensusClaim_AdministeredTwice_DoesNotAgree() =>
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, "census"), Administered(L1), Administered(L1)]).ShouldBeFalse();

    // Administered → census: the terminal belongs to an in-unit census claim, after it, on its chain.
    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("import")]
    [InlineData("Census")]
    [InlineData("census ")]
    public void Administered_AfterANonCensusClaim_DoesNotAgree(string kind) =>
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, kind), Administered(L1)]).ShouldBeFalse();

    [Fact]
    public void Administered_WithoutAnInUnitClaim_DoesNotAgree() =>
        AdministeredClaims.AgreeAtFreeze([Administered(L1)]).ShouldBeFalse();

    [Fact]
    public void Administered_BeforeItsClaim_DoesNotAgree() =>
        AdministeredClaims.AgreeAtFreeze([Administered(L1), Claimed(L1, "census")]).ShouldBeFalse();

    [Fact]
    public void Administered_AfterACensusClaimOnAnotherChain_DoesNotAgree() =>
        AdministeredClaims.AgreeAtFreeze([Claimed(L2, "census"), Administered(L1), Administered(L2)]).ShouldBeFalse();

    // A Claimed without its kind cannot be classified, so the unit fails closed whatever follows it.
    [Fact]
    public void AClaimWithoutItsKind_DoesNotAgree()
    {
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, kind: null)]).ShouldBeFalse();
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, kind: null), Administered(L1)]).ShouldBeFalse();
    }

    // EvidenceDraft permits an empty fact value, but an empty kind classifies nothing, as a missing one does
    // (EvidenceRecord treats an empty fact as absent), so it fails closed rather than reading as non-census.
    [Fact]
    public void AClaimWithAnEmptyKind_DoesNotAgree()
    {
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, kind: string.Empty)]).ShouldBeFalse();
        AdministeredClaims.AgreeAtFreeze([Claimed(L1, kind: string.Empty), Administered(L1)]).ShouldBeFalse();
    }

    [Fact]
    public void NullDrafts_AreAnArgumentError() =>
        Should.Throw<ArgumentNullException>(() => AdministeredClaims.AgreeAtFreeze(null!));

    private static EvidenceDraft Claimed(string ledgerKey, string? kind)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { [ClaimedFactNames.ClaimFactsHash] = Facts1 };
        if (kind is not null)
        {
            facts[ClaimedFactNames.InteractionKind] = kind;
        }

        return new(EvidenceStream.Ledger, ledgerKey, EvidenceTransitions.Claimed, Target, Activation, 1, DateTimeOffset.UnixEpoch, facts);
    }

    private static EvidenceDraft Administered(string ledgerKey) => Ledger(ledgerKey, EvidenceTransitions.Administered, 2);

    private static EvidenceDraft Ledger(string ledgerKey, string transition, long sequence) =>
        new(EvidenceStream.Ledger, ledgerKey, transition, Target, Activation, sequence, DateTimeOffset.UnixEpoch, new Dictionary<string, string>());
}
