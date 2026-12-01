using System.Net;
using System.Text;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Continuations;
using Ignixa.Federation.Tests.Integration.Reads;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// Public paged forward <c>_include</c> on the unsorted search path, through the real planner, Core resolver and response
/// shaping: every page, initial or continued, carries exactly the includes of its own emitted matches, fetched from the
/// owner each reference resolves to under the caller's current grants, and every failure of the stage is a whole-request
/// outcome. The two owners hold distinct <c>Patient/dup</c>, <c>Patient/cross</c> and <c>Organization/shared</c>.
/// </summary>
public sealed class PrimarySearchForwardIncludeTests
{
    private const string Include = "_include=Patient:organization";
    private const string Paged = "family=Doe&" + Include + "&_count=1";
    private const string OrganizationGrant = $"Federation:Host:Roles:{SearchWorld.ReaderRole}:2";
    private const string East = "https://fhir-east.example.org/";
    private const string West = "https://fhir-west.example.org/";

    // A relative reference resolves to the match's own owner; a registered absolute one to the owner it names.
    private static readonly Dictionary<string, string> TargetOf = new(StringComparer.Ordinal)
    {
        [East + "Patient/dup"] = East + "Organization/shared",
        [East + "Patient/cross"] = West + "Organization/shared",
        [West + "Patient/dup"] = West + "Organization/shared",
        [West + "Patient/cross"] = East + "Organization/shared",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryPageCarriesExactlyTheIncludesOfItsOwnMatchesFromTheOwnerEachReferenceNames(bool post)
    {
        using SearchHost host = Start(Owners());
        using SearchHost plain = Start(Owners());

        List<int> fetchesAfter = [];
        List<SearchResult> pages = await WalkAsync(host, post, Paged, fetchesAfter);
        List<SearchResult> without = await WalkAsync(plain, post, "family=Doe&_count=1");

        pages.Select(Matches).ShouldBe(without.Select(Matches));
        pages.SelectMany(Matches).ShouldBe(TargetOf.Keys, ignoreOrder: true);
        List<ShardCall> fetches = IncludeCalls(host);
        for (int i = 0; i < pages.Count; i++)
        {
            SearchResult page = pages[i];
            page.Link("self").ShouldBe(SearchWorld.PublicBase + "/Patient?" + Paged);
            IReadOnlyList<Entry> entries = Parse(page);
            entries.Select(e => e.Mode).ShouldBe(["match", "include"]);
            Entry include = entries[1];
            include.FullUrl.ShouldBe(TargetOf[entries[0].FullUrl]);
            await ShouldNameOneOwnerAsync(host, include);

            // One target fetch per page, to the include's owner, sent while that page was served.
            fetchesAfter[i].ShouldBe(i + 1);
            fetches[i].Shard.ShouldBe(include.FullUrl.StartsWith(East, StringComparison.Ordinal) ? "east" : "west");
            fetches[i].Parameters.ShouldBe("_id=shared");
        }

        // Includes never consume _count: the match cursor is the one the same search without _include walks.
        pages.Count.ShouldBe(without.Count);
        pages[^1].Link("next").ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayingAPageOnAnotherGatewayYieldsTheSameMatchesAndIncludes(bool post)
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(Owners(), s => s.Protection = ring.CreateProvider());
        using SearchHost peer = Start(Owners(), s => s.Protection = ring.CreateProvider());
        SearchResult first = await SendAsync(issuer, post, Paged);
        string next = first.Link("next").ShouldNotBeNull();

        SearchResult second = await issuer.FollowAsync(next);
        SearchResult replay = await peer.FollowAsync(next);

        second.StatusCode.ShouldBe(HttpStatusCode.OK, second.Body);
        replay.StatusCode.ShouldBe(HttpStatusCode.OK, replay.Body);
        Parse(second).Select(e => e.Mode).ShouldBe(["match", "include"]);
        replay.Entries.ShouldBe(second.Entries);
        Parse(replay).ShouldBe(Parse(second));
        Matches(second).ShouldNotBe(Matches(first));
        IncludeCalls(peer).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CacheBackedContinuationsServeTheIncludesOfEachPage(bool post)
    {
        using var ring = new IsolatedKeyRing();
        var cache = new ContractContinuationCache(TimeProvider.System);
        void Cached(SearchHostSetup s)
        {
            s.Protection = ring.CreateProvider();
            s.Settings["Federation:Tokens:MaxInlineTokenBytes"] = "64";
            s.ConfigureServices = services => services.AddSingleton<IContinuationCache>(cache);
        }

        using SearchHost issuer = Start(Owners(), Cached);
        using SearchHost peer = Start(Owners(), Cached);
        SearchResult first = await SendAsync(issuer, post, Paged);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        List<SearchResult> pages = [first];
        for (int i = 0; pages[^1].Link("next") is { } next; i++)
        {
            new Uri(next).Query.ShouldStartWith("?ct=" + ContinuationTokenService.ReferencePrefix, caseSensitivity: Case.Sensitive);
            SearchResult page = await (i % 2 == 0 ? peer : issuer).FollowAsync(next);
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            pages.Add(page);
        }

        pages.Count.ShouldBe(TargetOf.Count);
        pages.SelectMany(Matches).ShouldBe(TargetOf.Keys, ignoreOrder: true);
        foreach (SearchResult page in pages)
        {
            IReadOnlyList<Entry> entries = Parse(page);
            entries.Select(e => e.Mode).ShouldBe(["match", "include"]);
            entries[1].FullUrl.ShouldBe(TargetOf[entries[0].FullUrl]);
        }

        (IncludeCalls(issuer).Count + IncludeCalls(peer).Count).ShouldBe(TargetOf.Count);
        cache.Written.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeniedTargetTypeIsSuppressedWithoutAFetchOrItsName(bool post)
    {
        using SearchHost host = Start(Owners(), grantOrganization: false);

        List<SearchResult> pages = await WalkAsync(host, post, Paged);

        pages.Count.ShouldBe(TargetOf.Count);
        foreach (SearchResult page in pages)
        {
            ShouldBeSuppressed(page);
        }

        IncludeCalls(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task AGrantDowngradeBetweenPagesTakesEffectOnTheNextPage()
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost granted = Start(Owners(), s => s.Protection = ring.CreateProvider());
        using SearchHost downgraded = Start(Owners(), s => s.Protection = ring.CreateProvider(), grantOrganization: false);
        SearchResult first = await granted.GetAsync("/Patient?" + Paged);
        Parse(first).Select(e => e.Mode).ShouldBe(["match", "include"]);

        SearchResult second = await downgraded.FollowAsync(first.Link("next").ShouldNotBeNull());

        ShouldBeSuppressed(second);
        Matches(second).ShouldNotBe(Matches(first));
        IncludeCalls(downgraded).ShouldBeEmpty();
    }

    [Fact]
    public async Task AVersionedReferenceIncludesTheCurrentVersionWithThePolicyWarning()
    {
        var corpus = Corpus(east: [Patient("v1", "Organization/shared/_history/2"), Organization("east", "shared")]);
        using SearchHost host = Start(corpus);

        SearchResult result = await host.GetAsync("/Patient?family=Doe&" + Include);

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Select(e => (e.Mode, e.Code)).ShouldBe([("match", null), ("include", null), ("outcome", "not-supported")]);
        entries[1].FullUrl.ShouldBe(East + "Organization/shared");
        entries[1].Resource.ShouldBe(Encoding.UTF8.GetString(Organization("east", "shared").Json));
        IncludeCalls(host).ShouldHaveSingleItem().Parameters.ShouldBe("_id=shared");
    }

    [Theory]
    [InlineData(1, 1, "incomplete")]
    [InlineData(2, 2, null)]
    public async Task ThePerPageCapKeepsTheFirstIncludesAndOnlyAFurtherOneIsIncomplete(int cap, int kept, string? outcome)
    {
        var corpus = Corpus(east:
        [
            Patient("a", "Organization/o1"), Patient("b", "Organization/o2"), Organization("east", "o1"), Organization("east", "o2"),
        ]);
        using SearchHost host = Start(corpus, s => s.Settings["Federation:Limits:MaxIncludesPerPage"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture));

        SearchResult result = await host.GetAsync("/Patient?family=Doe&" + Include + "&_count=2");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Count(e => e.Mode == "match").ShouldBe(2);
        entries.Count(e => e.Mode == "include").ShouldBe(kept);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(outcome is null ? [] : [outcome]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIncludeRequestTheTransportCannotFitIsTooCostlyBeforeItIsSent(bool post)
    {
        using SearchHost host = Start(Owners(), s => s.Shards.RequestFits = r => r.Type.Value != "Organization");

        SearchResult refused = await SendAsync(host, post, Paged);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("too-costly");
        refused.Body.ShouldNotContain("Bundle");
        IncludeCalls(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnExhaustedFetchBudgetIsTooCostly()
    {
        // Two calls in all; the page spends at least one, so the include fetches from two owners cannot both be sent.
        var corpus = Corpus(
            east: [Patient("a", "Organization/o1"), Patient("b", West + "Organization/o2"), Organization("east", "o1")],
            west: [Organization("west", "o2")]);
        using SearchHost host = Start(corpus, s => s.Settings["Federation:Limits:BackendCallsPerShard"] = "1");

        SearchResult refused = await host.GetAsync("/Patient?family=Doe&" + Include + "&_count=2");

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        refused.IssueCode.ShouldBe("too-costly");
        refused.Body.ShouldNotContain("Bundle");

        // The resolver fetches owner by owner, so the first owner's fetch is sent and the second is refused unsent.
        IncludeCalls(host).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedIncludeFetchFailsTheWholeRequest(bool post)
    {
        using SearchHost host = Start(Owners(), s =>
        {
            ScriptedShards shards = s.Shards;
            shards.Fault = _ => shards.Calls.Any(IsInclude) ? new HttpRequestException("include owner down") : null;
        });

        SearchResult failed = await SendAsync(host, post, Paged);

        failed.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        failed.IssueCode.ShouldBe("exception");
        failed.Body.ShouldNotContain("Bundle");
        failed.Link("next").ShouldBeNull();
        IncludeCalls(host).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("uncertified", false)]
    [InlineData("uncertified", true)]
    [InlineData("forward chain only", false)]
    [InlineData("forward chain only", true)]
    public async Task AnIncludeWithoutExtractionEvidenceIsStillRefusedByThePlanner(string certification, bool post)
    {
        using SearchHost host = Start(Owners(), s => s.Capabilities = certification == "uncertified"
            ? SearchWorld.Capabilities()
            : SearchWorld.Capabilities(organizationForward: true));

        SearchResult refused = await SendAsync(host, post, Paged);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("not-supported");
        refused.Body.ShouldNotContain("Bundle");
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("total")]
    [InlineData("count zero")]
    [InlineData("summary count")]
    [InlineData("sort")]
    [InlineData("reverse chain")]
    [InlineData("forward chain")]
    public async Task OnlyTheOrdinaryUnsortedPagedShapeIsAdmitted(string shape)
    {
        string query = Paged;
        using SearchHost host = Start(Owners(), s =>
        {
            switch (shape)
            {
                case "total":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, exactCountShapes: ["Patient?family"]);
                    query = Paged + "&_total=accurate";
                    break;
                case "count zero":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, exactCountShapes: ["Patient?family"]);
                    query = "family=Doe&" + Include + "&_count=0";
                    break;
                case "summary count":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, exactCountShapes: ["Patient?family"]);
                    query = Paged + "&_summary=count";
                    break;
                case "sort":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, registry: SearchWorld.SortableRegistry);
                    query = Paged + "&_sort=_lastUpdated";
                    break;
                case "reverse chain":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, reverseChain: true, exactCountShapes: ["Patient?", "Patient?_id=,"]);
                    s.ConfigureServices = services => services.AddSingleton<IReadOnlyDictionary<ShardId, CountDialect>>(
                        s.Capabilities!.Registry.Shards.ToDictionary(shard => shard.Id, _ => CountDialect.CountZero));
                    query = "_has:Observation:subject:code=oracle-code&" + Include + "&_count=1";
                    break;
                case "forward chain":
                    s.Capabilities = SearchWorld.Capabilities(organizationInclude: true, organizationForward: true);
                    s.Settings["Federation:ChainResolution:Passthrough:0"] = "Patient.organization:Organization";
                    query = "organization.name=Acme&" + Include + "&_count=1";
                    break;
                default:
                    throw new InvalidOperationException("Unknown test case.");
            }
        });

        SearchResult refused = await host.GetAsync("/Patient?" + query);

        refused.StatusCode.ShouldBe(HttpStatusCode.NotImplemented, refused.Body);
        refused.IssueCode.ShouldBe("not-supported");
        refused.Body.ShouldNotContain("Bundle");
        host.Shards.Views.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(2, false, new[] { "p2", "p3" }, "incomplete")]
    [InlineData(2, true, new[] { "p2", "p3" }, "incomplete")]
    [InlineData(3, false, new[] { "p2", "p3", "p4" }, null)]
    public async Task ForwardAndReverseIncludesShareTheCapWithoutRepeatingAResource(int cap, bool reverseTruncated, string[] kept, string? outcome)
    {
        var resolver = new ScriptedRevIncludeResolver(ScriptedRevIncludeResolver.Returning(reverseTruncated,
            LinkedEntry("p2"), LinkedEntry("p3")));
        var corpus = Corpus(east:
        [
            new("Patient", "p1", Encoding.UTF8.GetBytes(
                """{"resourceType":"Patient","id":"p1","link":[{"other":{"reference":"Patient/p1"},"type":"seealso"},{"other":{"reference":"Patient/p2"},"type":"seealso"},{"other":{"reference":"Patient/p4"},"type":"seealso"}]}""")),
            new("Patient", "p2", Linked("p2")),
            new("Patient", "p4", Linked("p4")),
        ]);
        using SearchHost host = Start(corpus, s =>
        {
            s.Capabilities = SearchWorld.Capabilities(selfRevInclude: true, patientLinkInclude: true);
            s.Settings["Federation:Limits:MaxIncludesPerPage"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture);
            s.ConfigureServices = services =>
            {
                services.RemoveAll<IRevIncludePageResolver>();
                services.AddSingleton<IRevIncludePageResolver>(resolver);
            };
        });

        SearchResult result = await host.GetAsync("/Patient?_id=p1&_include=Patient:link:Patient&_revinclude=Patient:link");

        result.StatusCode.ShouldBe(HttpStatusCode.OK, result.Body);
        IReadOnlyList<Entry> entries = Parse(result);
        entries.Where(e => e.Mode == "match").Select(e => e.FullUrl).ShouldBe([East + "Patient/p1"]);
        entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).ShouldBe([.. kept.Select(id => East + "Patient/" + id)]);
        entries.Where(e => e.Mode == "outcome").Select(e => e.Code).ShouldBe(outcome is null ? [] : [outcome]);
        resolver.Calls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task DeniedReverseAndForwardTargetsAreReportedByOneSuppressedOutcome()
    {
        var resolver = new ScriptedRevIncludeResolver();
        using SearchHost host = Start(Owners(), s =>
        {
            s.Capabilities = SearchWorld.Capabilities(revInclude: true, conditionRevInclude: true, organizationInclude: true);
            s.ConfigureServices = services =>
            {
                services.RemoveAll<IRevIncludePageResolver>();
                services.AddSingleton<IRevIncludePageResolver>(resolver);
            };
        }, grantOrganization: false);

        SearchResult result = await host.GetAsync("/Patient?" + Paged + "&_revinclude=Condition:subject");

        ShouldBeSuppressed(result);
        resolver.Calls.ShouldBeEmpty();
        IncludeCalls(host).ShouldBeEmpty();
    }

    private sealed record Entry(string Mode, string FullUrl, string? Alias, string? Alternate, string? Code, string Resource);

    private static async Task ShouldNameOneOwnerAsync(SearchHost host, Entry include)
    {
        (string shard, string alias, string baseUrl) = include.FullUrl.StartsWith(East, StringComparison.Ordinal)
            ? ("east", "k7q2", East)
            : ("west", "p9xm", West);
        string id = include.FullUrl[(baseUrl + "Organization/").Length..];
        string bytes = Encoding.UTF8.GetString(Organization(shard, id).Json);
        include.Alias.ShouldBe(alias);
        include.Alternate.ShouldBe($"{SearchWorld.PublicBase}/shards/{alias}/Organization/{id}");
        include.Resource.ShouldBe(bytes);

        // The qualified read behind the alternate link resolves this owner's copy of the shared id.
        SearchResult read = await host.GetAsync(SearchHost.ToLocal(include.Alternate!));
        read.StatusCode.ShouldBe(HttpStatusCode.OK, read.Body);
        read.Body.ShouldBe(bytes);
    }

    private static void ShouldBeSuppressed(SearchResult page)
    {
        page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
        IReadOnlyList<Entry> entries = Parse(page);
        entries.Select(e => (e.Mode, e.Code)).ShouldBe([("match", null), ("outcome", "suppressed")]);
        entries[1].Resource.ShouldNotContain("Organization", caseSensitivity: Case.Sensitive);
        entries[1].Resource.ShouldNotContain("Condition", caseSensitivity: Case.Sensitive);
    }

    private static string[] Matches(SearchResult page) => [.. Parse(page).Where(e => e.Mode == "match").Select(e => e.FullUrl)];

    private static bool IsInclude(ShardCall call) => call.Parameters?.StartsWith("_id=", StringComparison.Ordinal) == true;

    private static List<ShardCall> IncludeCalls(SearchHost host) => [.. host.Shards.Calls.Where(IsInclude)];

    private static async Task<List<SearchResult>> WalkAsync(SearchHost host, bool post, string query, List<int>? fetchesAfter = null)
    {
        SearchResult first = await SendAsync(host, post, query);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
        fetchesAfter?.Add(IncludeCalls(host).Count);
        List<SearchResult> pages = [first];
        while (pages[^1].Link("next") is { } next)
        {
            SearchResult page = await host.FollowAsync(next);
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            fetchesAfter?.Add(IncludeCalls(host).Count);
            pages.Add(page);
        }

        return pages;
    }

    private static IReadOnlyList<Entry> Parse(SearchResult result) =>
        result.Json.TryGetProperty("entry", out System.Text.Json.JsonElement entries)
            ?
            [
                .. entries.EnumerateArray().Select(e => new Entry(
                    e.TryGetProperty("search", out System.Text.Json.JsonElement search) ? search.GetProperty("mode").GetString()! : "none",
                    e.GetProperty("fullUrl").GetString()!,
                    e.TryGetProperty("extension", out System.Text.Json.JsonElement extensions)
                        ? extensions.EnumerateArray().Where(x => x.GetProperty("url").GetString() == FederationExtensions.SourceShardUrl)
                            .Select(x => x.GetProperty("valueString").GetString()).SingleOrDefault()
                        : null,
                    e.TryGetProperty("link", out System.Text.Json.JsonElement links)
                        ? links.EnumerateArray().Where(l => l.GetProperty("relation").GetString() == "alternate")
                            .Select(l => l.GetProperty("url").GetString()).SingleOrDefault()
                        : null,
                    e.GetProperty("resource").TryGetProperty("issue", out System.Text.Json.JsonElement issues)
                        ? issues[0].GetProperty("code").GetString()
                        : null,
                    e.GetProperty("resource").GetRawText())),
            ]
            : [];

    private static Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> Owners() => Corpus(
        east: [Patient("dup", "Organization/shared"), Patient("cross", West + "Organization/shared"), Organization("east", "shared")],
        west: [Patient("dup", "Organization/shared"), Patient("cross", East + "Organization/shared"), Organization("west", "shared")]);

    private static Dictionary<string, IReadOnlyList<SearchWorld.SeedResource>> Corpus(
        IReadOnlyList<SearchWorld.SeedResource>? east = null, IReadOnlyList<SearchWorld.SeedResource>? west = null) =>
        new(StringComparer.Ordinal) { ["east"] = east ?? [], ["west"] = west ?? [] };

    private static SearchWorld.SeedResource Patient(string id, string organization) => new("Patient", id, Encoding.UTF8.GetBytes(
        $$$"""{"resourceType":"Patient","id":"{{{id}}}","name":[{"family":"Doe"}],"managingOrganization":{"reference":"{{{organization}}}"}}"""));

    private static SearchWorld.SeedResource Organization(string shard, string id) => new("Organization", id, Encoding.UTF8.GetBytes(
        $$"""{"resourceType":"Organization","id":"{{id}}","name":"{{shard}} {{id}}"}"""));

    private static byte[] Linked(string id) => Encoding.UTF8.GetBytes($$"""{"resourceType":"Patient","id":"{{id}}"}""");

    private static ShardEntry LinkedEntry(string id) =>
        new(new ResourceKey(ShardId.Parse("east"), ResourceType.Parse("Patient"), ResourceId.Parse(id)), null, null, Linked(id));

    private static Task<SearchResult> SendAsync(SearchHost host, bool post, string query) =>
        post ? host.PostFormAsync("/Patient/_search", query) : host.GetAsync("/Patient?" + query);

    private static SearchHost Start(
        IReadOnlyDictionary<string, IReadOnlyList<SearchWorld.SeedResource>> corpus,
        Action<SearchHostSetup>? configure = null,
        bool grantOrganization = true) =>
        SearchHost.Start(setup =>
        {
            setup.Capabilities = SearchWorld.Capabilities(organizationInclude: true);
            if (grantOrganization)
            {
                setup.Settings[OrganizationGrant] = "Organization";
            }

            setup.Shards.Resources = corpus;
            setup.Shards.FilterGeneratedIds = true;
            configure?.Invoke(setup);
            Action<IServiceCollection>? prior = setup.ConfigureServices;
            var reads = new ScriptedReadBinding { Script = call => Read(corpus, call) };
            setup.ConfigureServices = services =>
            {
                prior?.Invoke(services);
                services.AddSingleton<IShardReadBinding>(reads);
            };
        });

    private static ShardReadResult Read(IReadOnlyDictionary<string, IReadOnlyList<SearchWorld.SeedResource>> corpus, ReadCall call)
    {
        call.Budget.BeforeBackendCall();
        SearchWorld.SeedResource? seed = corpus[call.Key.Shard.Value]
            .FirstOrDefault(r => r.Type == call.Key.Type.Value && r.Id == call.Key.Id.Value);
        if (seed is null)
        {
            return ShardReadResult.NotFound;
        }

        call.Budget.OnResponseBytesConsumed(seed.Json.Length);
        return ShardReadResult.Found(new ShardEntry(call.Key, null, null, seed.Json));
    }
}
