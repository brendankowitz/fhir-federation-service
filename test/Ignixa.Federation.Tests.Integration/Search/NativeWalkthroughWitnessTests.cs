using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The success rule the opt-in native walkthrough applies to the raw gateway pages, checked offline against synthetic
/// Bundles so the witness cannot pass on a wrong search mode, a non-canonical owner URL, an extra entry or swapped given names.
/// </summary>
public sealed class NativeWalkthroughWitnessTests
{
    private const string East = "https://localhost:5001/tenant/1";
    private const string West = "https://localhost:5002";

    [Fact]
    public void TwoMatchesOfDupAtTheCanonicalOwnerUrls_Pass()
    {
        NameWalkthroughWitness.AssertExactlyTheTwoDups(
            [Page(Match($"{East}/Patient/dup", "Eli")), Page(Match($"{West}/Patient/dup", "Gus"))],
            East + "/",
            West);
    }

    [Fact]
    public void TheSameTwoMatchesOnOnePage_InEitherOrder_Pass()
    {
        NameWalkthroughWitness.AssertExactlyTheTwoDups(
            [Page(Match($"{West}/Patient/dup", "Gus"), Match($"{East}/Patient/dup", "Eli"))],
            East,
            West);
    }

    [Fact]
    public void ADupMarkedInclude_EvenAtTheRightUrl_Fails()
    {
        Fails(Page(Match($"{East}/Patient/dup", "Eli")), Page(Match($"{West}/Patient/dup", "Gus", mode: "include")));
    }

    [Theory]
    [InlineData("/Patient/dup/_history/1")]
    [InlineData("/Patient/dup?_format=json")]
    [InlineData("/Patient/dup/")]
    [InlineData("/Patient/other")]
    public void ANonCanonicalEastUrl_Fails(string suffix)
    {
        Fails(Page(Match(East + suffix, "Eli")), Page(Match($"{West}/Patient/dup", "Gus")));
    }

    [Fact]
    public void AnotherHost_Fails()
    {
        Fails(Page(Match("https://localhost:5003/Patient/dup", "Eli")), Page(Match($"{West}/Patient/dup", "Gus")));
    }

    [Fact]
    public void AThirdIncludeEntry_Fails()
    {
        Fails(
            Page(Match($"{East}/Patient/dup", "Eli")),
            Page(Match($"{West}/Patient/dup", "Gus"), Match($"{East}/Patient/cedar", "Cedar", mode: "include")));
    }

    [Fact]
    public void AnOutcomeEntry_Fails()
    {
        Fails(
            Page(Match($"{East}/Patient/dup", "Eli")),
            Page(Match($"{West}/Patient/dup", "Gus"), """{"search":{"mode":"outcome"},"resource":{"resourceType":"OperationOutcome"}}"""));
    }

    [Fact]
    public void ADuplicateOfOneOwner_Fails()
    {
        Fails(Page(Match($"{East}/Patient/dup", "Eli")), Page(Match($"{East}/Patient/dup", "Eli")));
    }

    [Fact]
    public void AMissingMatch_Fails()
    {
        Fails(Page(Match($"{East}/Patient/dup", "Eli")));
    }

    [Fact]
    public void SwappedGivenNames_Fail()
    {
        Fails(Page(Match($"{East}/Patient/dup", "Gus")), Page(Match($"{West}/Patient/dup", "Eli")));
    }

    [Fact]
    public void AMatchWithoutSearchMode_Fails()
    {
        Fails(
            Page(Match($"{East}/Patient/dup", "Eli")),
            Page($$$"""{"fullUrl":"{{{West}}}/Patient/dup","resource":{"resourceType":"Patient","id":"dup","name":[{"family":"Orchid","given":["Gus"]}]}}"""));
    }

    [Fact]
    public void AnEastMatchWhoseFamilyIsCedar_Fails()
    {
        Fails(Page(Match($"{East}/Patient/dup", "Eli", family: "Cedar")), Page(Match($"{West}/Patient/dup", "Gus")));
    }

    [Fact]
    public void AWestMatchWhoseFamilyIsCedar_Fails()
    {
        Fails(Page(Match($"{East}/Patient/dup", "Eli")), Page(Match($"{West}/Patient/dup", "Gus", family: "Cedar")));
    }

    [Fact]
    public void AWrongResourceId_Fails()
    {
        Fails(Page(Match($"{East}/Patient/dup", "Eli", id: "other")), Page(Match($"{West}/Patient/dup", "Gus")));
    }

    private static void Fails(params string[] pages) =>
        Should.Throw<ShouldAssertException>(() => NameWalkthroughWitness.AssertExactlyTheTwoDups(pages, East, West));

    private static string Page(params string[] entries) =>
        $$"""{"resourceType":"Bundle","type":"searchset","entry":[{{string.Join(",", entries)}}]}""";

    private static string Match(string fullUrl, string given, string mode = "match", string id = "dup", string family = "Orchid") =>
        $$$"""{"fullUrl":"{{{fullUrl}}}","search":{"mode":"{{{mode}}}"},"resource":{"resourceType":"Patient","id":"{{{id}}}","name":[{"family":"{{{family}}}","given":["{{{given}}}"]}]}}""";
}
