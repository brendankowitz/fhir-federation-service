using System.Globalization;
using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;
using static Ignixa.Federation.Tests.Placement.Fixtures.WireBaselines;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// The detector refuses malformed or incomplete walks as <see cref="FindingReason.InvalidArtifact"/> before any
/// comparison. Each row mutates the <c>offline.search.mixed</c> baseline once; the untouched baseline is the twin.
/// </summary>
public sealed class AuthoritativeCopyDetectorNormalizationTests
{
    private const string Root = PlacementFixtures.GatewayRoot;

    private const string MalformedToken = "The next link token is not a percent-encoded UTF-8 query value.";

    private const string MalformedText = "The page body is not well-formed Unicode text.";

    private const string SelfLink = "The page does not carry exactly one self link naming the case's request.";

    private static readonly Dictionary<string, (Func<IReadOnlyList<ObservedPage>> Walk, Finding[] Findings)> Mutations = new(StringComparer.Ordinal)
    {
        ["no page"] = (() => [], [Invalid(null, null, "No page was observed.")]),
        ["status 503"] = (() => [.. SearchMixed.Select((page, index) => index == 1 ? page with { Status = 503 } : page)], [Invalid(2, null, "The page has status 503, not 200.")]),
        ["not json"] = (() => [new ObservedPage(200, "<html>oops</html>"), .. SearchMixed.Skip(1)], [Invalid(1, null, "The page body is not a JSON object.")]),
        ["not a searchset"] = (() => SearchMixed.EditPage(1, bundle => bundle["type"] = "batch-response"), [Invalid(1, null, "The page is not a searchset Bundle.")]),
        ["previous relation"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]!.AsArray().Add(Link("previous", Root + "/Patient?ct=" + Cursor(0)))), [Invalid(1, null, "A link relation is neither self nor next.")]),
        ["upper-case next"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["relation"] = "NEXT"), [Invalid(1, null, "A link relation is neither self nor next.")]),
        ["self link for another search"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]![0]!["url"] = Root + "/Patient?_id=dup,east-only&_count=1"), [Invalid(1, null, SelfLink)]),
        ["self link under another root"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]![0]!["url"] = "https://east.placement.test/tenant-a/Patient?_id=dup,tok-pat-east&_count=1"), [Invalid(1, null, SelfLink)]),
        ["no self link"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]!.AsArray().RemoveAt(0)), [Invalid(1, null, SelfLink)]),
        ["two self links"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]!.AsArray().Add(bundle["link"]![0]!.DeepClone())), [Invalid(1, null, SelfLink)]),
        ["later self link for another search"] = (() => SearchMixed.EditPage(2, bundle => bundle["link"]![0]!["url"] = Root + "/Patient?_id=dup,east-only&_count=1"), [Invalid(2, null, SelfLink)]),
        ["no self link on the last page"] = (() => SearchMixed.EditPage(3, bundle => bundle["link"]!.AsArray().RemoveAt(0)), [Invalid(3, null, SelfLink)]),
        ["two next links"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]!.AsArray().Add(Link("next", Root + "/Patient?ct=" + Cursor(9)))), [Invalid(1, null, "The page 1 has 2 next links.")]),
        ["foreign next"] = (
            () => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = "https://east.placement.test/tenant-a/Patient?ct=" + Cursor(1)),
            [Invalid(1, null, "The page 1 has a next link that is not an absolute url under the shard base it was fetched from.")]),
        ["next for another type"] = (
            () => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = Root + "/Observation?ct=" + Cursor(1)),
            [Invalid(1, null, "The next link is not an opaque continuation of the gateway search for Patient.")]),
        ["next with an empty token"] = (
            () => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct="),
            [Invalid(1, null, "The next link is not an opaque continuation of the gateway search for Patient.")]),
        ["next with a second parameter"] = (
            () => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + Cursor(1) + "&_count=1"),
            [Invalid(1, null, "The next link is not an opaque continuation of the gateway search for Patient.")]),
        ["truncated"] = (() => [.. SearchMixed.Take(2)], [Invalid(2, null, "The last observed page has a next link, so the walk is truncated.")]),
        ["missing next"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]!.AsArray().RemoveAt(1)), [Invalid(1, null, "The page has no next link, but another page follows.")]),
        ["cycle"] = (() => SearchMixed.EditPage(2, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + Cursor(1)), [Invalid(2, null, "The page repeats an earlier next link.")]),
        ["cycle through an escaped token"] = (() => SearchMixed.EditPage(2, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + Uri.HexEscape(Cursor(1)[0]) + Cursor(1)[1..]), [Invalid(2, null, "The page repeats an earlier next link.")]),
        ["next token with a lone percent"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + Cursor(1) + "%"), [Invalid(1, null, MalformedToken)]),
        ["next token with a truncated escape"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + Cursor(1) + "%3"), [Invalid(1, null, MalformedToken)]),
        ["next token with a non-hex escape"] = (() => SearchMixed.EditPage(2, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + Cursor(2) + "%G2"), [Invalid(2, null, MalformedToken)]),
        ["next token escaping invalid UTF-8"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + Cursor(1) + "%FF"), [Invalid(1, null, MalformedToken)]),
        ["next token escaping an encoded surrogate"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + Cursor(1) + "%ED%A0%80"), [Invalid(1, null, MalformedToken)]),
        ["next token with a non-ASCII character"] = (() => SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + Cursor(1) + "\u00e9"), [Invalid(1, null, MalformedToken)]),
        ["entry object"] = (() => SearchMixed.EditPage(1, bundle => bundle["entry"] = new JsonObject()), [Invalid(1, null, "The entry element is not an array of objects.")]),
        ["entry null"] = (() => SearchMixed.EditPage(3, bundle => bundle["entry"] = null), [Invalid(3, null, "The entry element is not an array of objects.")]),
        ["total null on a walk that requested none"] = (() => SearchMixed.EditPage(1, bundle => bundle["total"] = null), [Invalid(1, null, "The page carries a total, but none was requested.")]),
        ["search a scalar"] = (() => SearchMixed.EditPage(1, bundle => bundle["entry"]![0]!["search"] = "match"), [Invalid(1, null, "Entry 1 search is not an object.")]),
        ["meta a scalar"] = (
            () => Walk(MixedSearch, [EastDup], [WestDup], [EastOwner.Edit(resource => resource["meta"] = "1")]),
            [Invalid(3, "east:Patient/tok-pat-east", "Entry 1 resource meta is not an object.")]),
        ["duplicate bundle key"] = (
            () => [SearchMixed[0] with { Body = SearchMixed[0].Body.Replace("\"type\":\"searchset\"", "\"type\":\"searchset\",\"type\":\"searchset\"", StringComparison.Ordinal) }, .. SearchMixed.Skip(1)],
            [Invalid(1, null, "The page body is not a JSON object.")]),
        ["duplicate resource key"] = (
            () => [.. SearchMixed.Take(2), SearchMixed[2] with { Body = SearchMixed[2].Body.Replace("\"active\":true", "\"active\":true,\"active\":true", StringComparison.Ordinal) }],
            [Invalid(3, null, "The page body is not a JSON object.")]),
        ["escaped lone surrogate in an ignored bundle property name"] = (() => Spliced(1, "\"type\":\"searchset\"", "\"type\":\"searchset\",\"\\uD800\":1"), [Invalid(1, null, MalformedText)]),
        ["escaped lone surrogate in an ignored resource property name"] = (() => Spliced(2, "\"active\":true", "\"\\uDC00active\":true"), [Invalid(2, null, MalformedText)]),
        ["escaped lone surrogate in the search mode"] = (() => Spliced(1, "\"mode\":\"match\"", "\"mode\":\"match\\uD800\""), [Invalid(1, null, MalformedText)]),
        ["escaped lone surrogate in the resource id"] = (() => Spliced(3, "\"id\":\"tok-pat-east\"", "\"id\":\"tok-pat-east\\uDBFF\""), [Invalid(3, null, MalformedText)]),
        ["escaped lone surrogate in the family marker"] = (() => Spliced(1, "\"family\":\"Orchid\"", "\"family\":\"Orchid\\uDFFF\""), [Invalid(1, null, MalformedText)]),
        ["raw lone surrogate in an ignored string value"] = (() => Spliced(2, "\"active\":true", "\"active\":\"\uD800\""), [Invalid(2, null, MalformedText)]),
        ["raw lone surrogate in an ignored property name"] = (() => Spliced(1, "\"type\":\"searchset\"", "\"type\":\"searchset\",\"\uDC00\":1"), [Invalid(1, null, MalformedText)]),
        ["outcome entry"] = (() => SearchMixed.EditPage(1, bundle => bundle["entry"]![0]!["search"]!["mode"] = "outcome"), [Invalid(1, null, "Entry 1 has a search mode other than match or include.")]),
        ["no mode"] = (() => SearchMixed.EditPage(1, bundle => bundle["entry"]![0]!.AsObject().Remove("search")), [Invalid(1, null, "Entry 1 has a search mode other than match or include.")]),
        ["relative fullUrl"] = (() => Walk(MixedSearch, [EastDup with { FullUrl = "Patient/dup" }], [WestDup], [EastOwner]), [Invalid(1, null, "Entry 1 fullUrl is not an absolute url on a known shard base.")]),
        ["unknown base"] = (
            () => Walk(MixedSearch, [EastDup with { FullUrl = "https://north.placement.test/tenant-a/Patient/dup" }], [WestDup], [EastOwner]),
            [Invalid(1, null, "Entry 1 fullUrl is not an absolute url on a known shard base.")]),
        ["fullUrl with a query"] = (
            () => Walk(MixedSearch, [EastDup with { FullUrl = "https://east.placement.test/tenant-a/Patient/dup?x=1" }], [WestDup], [EastOwner]),
            [Invalid(1, null, "Entry 1 fullUrl is not an absolute url on a known shard base.")]),
        ["body of another resource"] = (
            () => Walk(MixedSearch, [EastDup.WithResourceOf(EastOwner)], [WestDup], [EastOwner]),
            [Invalid(1, "east:Patient/dup", "Entry 1 resource is not the one its fullUrl names.")]),
        ["wrong alias"] = (
            () => Walk(MixedSearch, [EastDup with { Alias = "p5w8" }], [WestDup], [EastOwner]),
            [Invalid(1, "east:Patient/dup", "Entry 1 does not carry exactly one source-shard extension with its shard's alias.")]),
        ["two source-shard extensions"] = (
            () => SearchMixed.EditPage(1, bundle => bundle["entry"]![0]!["extension"]!.AsArray().Add(new JsonObject { ["url"] = WireEntry.SourceShardUrl, ["valueString"] = "k7q2" })),
            [Invalid(1, "east:Patient/dup", "Entry 1 does not carry exactly one source-shard extension with its shard's alias.")]),
        ["no physical row"] = (
            () => Walk(MixedSearch, [EastDup], [WestDup], [EastOwner], [Ghost()]),
            [Invalid(4, "east:Patient/ghost", "Entry 1 names no physical row on its shard.")]),
        ["changed copied version"] = (
            () => Walk(MixedSearch, [EastDup], [WestDup], [EastOwner], [StageOwner.WithVersion("2")]),
            [Invalid(4, "stage:Patient/tok-pat-east", "Entry 1 versionId differs from its physical row.")]),
        ["changed owner version"] = (
            () => Walk(MixedSearch, [EastDup], [WestDup], [EastOwner.WithVersion("2")]),
            [Invalid(3, "east:Patient/tok-pat-east", "Entry 1 versionId differs from its physical row.")]),
        ["copy's instant on the owner"] = (
            () => Walk(MixedSearch, [EastDup], [WestDup], [EastOwner.Edit(resource => resource["meta"]!["lastUpdated"] = "2026-12-02T00:00:00.000Z")]),
            [Invalid(3, "east:Patient/tok-pat-east", "Entry 1 lastUpdated differs from its physical row.")]),
        ["unreadable instant"] = (
            () => Walk(MixedSearch, [EastDup], [WestDup], [EastOwner.Edit(resource => resource["meta"]!["lastUpdated"] = "yesterday")]),
            [Invalid(3, "east:Patient/tok-pat-east", "Entry 1 lastUpdated differs from its physical row.")]),
        ["swapped dup bodies"] = (
            () => Walk(MixedSearch, [EastDup.WithResourceOf(WestDup)], [WestDup.WithResourceOf(EastDup)], [EastOwner]),
            [Invalid(1, "east:Patient/dup", "Entry 1 marker differs from its physical row."), Invalid(2, "west:Patient/dup", "Entry 1 marker differs from its physical row.")]),
        ["short of the page size"] = (() => Walk(MixedSearch, [], [EastDup], [WestDup, EastOwner]), [Invalid(1, null, "The page has 0 matches, not the page size 1."), Invalid(3, null, "The last page has 2 matches, more than the page size 1.")]),
        ["over the page size"] = (() => Walk(MixedSearch, [EastDup, WestDup], [EastOwner]), [Invalid(1, null, "The page has 2 matches, not the page size 1.")]),
    };

    public static TheoryData<string> MutationNames => [.. Mutations.Keys];

    /// <summary>
    /// The owner's true instant in forms a FHIR instant does not take. The zoneless ones are written in this machine's
    /// zone, so a parser that reads a missing zone as local time would accept every one of them on any machine. The rest
    /// break the lexical shape: a point with no digit after it, an offset that is not <c>±hh:mm</c>, or a fraction finer
    /// than a tick, which no stored instant can equal without rounding.
    /// </summary>
    public static TheoryData<string> NonInstants
    {
        get
        {
            DateTimeOffset local = PlacementFixtures.SeededAt.ToLocalTime();
            return
            [
                local.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture),
                local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
                local.ToString("MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture),
                "2026-12-01 00:00:00Z",
                "2026-12-01T00:00Z",
                "2026-12-01T00:00:00.Z",
                "2026-12-01T00:00:00+0:00",
                "2026-12-01T00:00:00+0000",
                "2026-12-01T00:00:00+00",
                "2026-12-01T00:00:00z",
                "2026-12-01T00:00:00.00000001Z",
                "2026-12-01T00:00:00.000000005+00:00",
                "2026-12-01T00:00:00Z\n",
            ];
        }
    }

    [Fact]
    public void Baseline_HasNoFindings() =>
        Judge(SearchMixed).ShouldBeEmpty();

    [Fact]
    public void EmptyTerminalPage_IsAccepted() =>
        Judge(Walk(MixedSearch, [EastDup], [WestDup], [EastOwner], [])).ShouldBeEmpty();

    // The corrected twins of the malformed-token rows: well-formed escapes, '+' and multi-byte UTF-8 stay opaque and pass.
    [Theory]
    [InlineData("%E2%9C%93")]
    [InlineData("a+b")]
    [InlineData("%2b%2F")]
    public void WellFormedEscapedToken_IsAccepted(string token) =>
        Judge(SearchMixed.EditPage(1, bundle => bundle["link"]![1]!["url"] = Root + "/Patient?ct=" + token)).ShouldBeEmpty();

    // The corrected twin of the lone-surrogate rows: an escaped surrogate pair is one well-formed character.
    [Fact]
    public void EscapedSurrogatePairInAnIgnoredPropertyName_IsAccepted() =>
        Judge(Spliced(1, "\"type\":\"searchset\"", "\"type\":\"searchset\",\"\\uD83D\\uDE00\":1")).ShouldBeEmpty();

    // The corrected twins of the non-instant rows: the same instant with its zone, as Z or any numeric offset, and with
    // any number of insignificant trailing fractional zeros, even past a tick's precision.
    [Theory]
    [InlineData("2026-12-01T00:00:00Z")]
    [InlineData("2026-12-01T00:00:00.0Z")]
    [InlineData("2026-12-01T00:00:00.00000000Z")]
    [InlineData("2026-12-01T00:00:00.000000000000-00:00")]
    [InlineData("2026-12-01T00:00:00.000+00:00")]
    [InlineData("2026-12-01T13:00:00.000+13:00")]
    [InlineData("2026-11-30T19:00:00-05:00")]
    public void InstantWithItsZone_IsAccepted(string instant) =>
        Judge(Walk(MixedSearch, [EastDup], [WestDup], [EastOwner.Edit(resource => resource["meta"]!["lastUpdated"] = instant)])).ShouldBeEmpty();

    // A well-formed instant one tick either side of the owner's is another instant, so the fraction is read, not dropped.
    [Theory]
    [InlineData("2026-12-01T00:00:00.0000001Z")]
    [InlineData("2026-11-30T23:59:59.9999999Z")]
    [InlineData("2026-12-01T00:00:00.00000010+00:00")]
    public void NeighbouringInstant_IsALastUpdatedDrift(string instant) => LastUpdatedShouldDrift(instant);

    [Theory]
    [MemberData(nameof(NonInstants))]
    public void NonInstant_IsALastUpdatedDrift(string instant) => LastUpdatedShouldDrift(instant);

    [Theory]
    [MemberData(nameof(MutationNames))]
    public void Mutation_IsAnInvalidArtifactAndNothingElse(string mutation)
    {
        (Func<IReadOnlyList<ObservedPage>> walk, Finding[] findings) = Mutations[mutation];

        Judge(walk()).ShouldBe(findings);
    }

    [Fact]
    public void InvalidArtifact_HidesEveryOtherFinding()
    {
        // The owner is missing, which a comparison would report; the malformed later page must suppress it.
        IReadOnlyList<ObservedPage> walk = Walk(MixedSearch, [EastDup], [WestDup], [EastDup.WithVersion("7")]);

        IReadOnlyList<Finding> findings = Judge(walk);

        findings.ShouldBe([Invalid(3, "east:Patient/dup", "Entry 1 versionId differs from its physical row.")]);
        ServedText.ShouldNotBeEchoedBy(findings, walk);
    }

    [Theory]
    [MemberData(nameof(MutationNames))]
    public void Details_NameNoContinuationTokenOrBody(string mutation)
    {
        IReadOnlyList<ObservedPage> walk = Mutations[mutation].Walk();

        IReadOnlyList<Finding> findings = Judge(walk);

        findings.ShouldNotBeEmpty();
        findings.ShouldAllBe(finding => finding.Detail != null);
        ServedText.ShouldNotBeEchoedBy(findings, walk);
    }

    [Theory]
    [InlineData("code")]
    [InlineData("subject")]
    public void ObservationMarkerElementAsAScalar_IsAMarkerDrift(string element)
    {
        IReadOnlyList<ObservedPage> walk = Walk(ZaneChain, [EastTok1.Edit(resource => resource[element] = "tok-amber"), EastTok2], [EastTok3, EastTok4]);

        IReadOnlyList<Finding> findings = AuthoritativeCopyDetector.Judge(PlacementCases.Get("placement.chain.local"), Root, walk);

        findings.ShouldBe(
            [new Finding(Surface.Chain, FindingReason.InvalidArtifact, 1, ResourceKey.Parse("east:Observation/tok-e-1"), null, 0, 0, "Entry 1 marker differs from its physical row.")]);
        ServedText.ShouldNotBeEchoedBy(findings, walk);
    }

    private static void LastUpdatedShouldDrift(string instant)
    {
        IReadOnlyList<ObservedPage> walk = Walk(MixedSearch, [EastDup], [WestDup], [EastOwner.Edit(resource => resource["meta"]!["lastUpdated"] = instant)]);

        IReadOnlyList<Finding> findings = Judge(walk);

        findings.ShouldBe([Invalid(3, "east:Patient/tok-pat-east", "Entry 1 lastUpdated differs from its physical row.")]);
        ServedText.ShouldNotBeEchoedBy(findings, walk);
    }

    private static IReadOnlyList<Finding> Judge(IReadOnlyList<ObservedPage> walk) =>
        AuthoritativeCopyDetector.Judge(PlacementCases.Get("offline.search.mixed"), Root, walk);

    /// <summary>The baseline with one exact text splice on one page's raw body, so malformed text survives to the detector.</summary>
    private static IReadOnlyList<ObservedPage> Spliced(int page, string from, string to) =>
    [
        .. SearchMixed.Select((observed, index) => index != page - 1 ? observed
            : observed.Body.Contains(from, StringComparison.Ordinal) ? observed with { Body = observed.Body.Replace(from, to, StringComparison.Ordinal) }
            : throw new InvalidOperationException($"Page {page} has no '{from}' to splice.")),
    ];

    private static Finding Invalid(int? page, string? key, string detail) =>
        new(Surface.Search, FindingReason.InvalidArtifact, page, key is null ? null : ResourceKey.Parse(key), null, 0, 0, detail);

    private static JsonObject Link(string relation, string url) => new() { ["relation"] = relation, ["url"] = url };

    private static WireEntry Ghost() =>
        new(
            "https://east.placement.test/tenant-a/Patient/ghost",
            "k7q2",
            """{"resourceType":"Patient","id":"ghost","meta":{"versionId":"1","lastUpdated":"2026-12-01T00:00:00.000Z"},"name":[{"family":"Orchid","given":["Eli"]}]}""");
}
