using System.Net;
using System.Text;
using System.Text.Json;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Budgets;
using Ignixa.Federation.Tests.Integration.Continuations;
using Ignixa.Federation.Tests.Integration.Reads;
using Ignixa.Specification.ValueSets.Normative;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The production <see cref="RevIncludePageResolver"/> as the configured host binds it by default, behind the real HTTP
/// pipeline; no test here registers a resolver unless it overrides the default. The scripted shards answer a source lookup
/// with the Observations whose literal <c>subject</c> is one of the requested spellings, so an include appears only when the
/// adapter asked the right shard for the right owner.
/// </summary>
public sealed class RevIncludePageResolverTests
{
    private const string Paged = "name=Orchid&_revinclude=Observation:subject&_count=1";
    private const string EastObservation = "https://fhir-east.example.org/Observation/obs-dup";
    private const string WestObservation = "https://fhir-west.example.org/Observation/obs-dup";
    private const string WestCrossReference = "https://fhir-west.example.org/Observation/obs-dup-xref";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachPageLooksUpOnlyItsEmittedOwnerAndReturnsTheExactSourceCopies(bool post)
    {
        using SearchHost host = Start();

        SearchResult first = await SendAsync(host, post, Paged);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        Parse(first).ShouldBe([("match", SearchWorld.EastDupUrl), ("include", EastObservation), ("include", WestCrossReference)]);
        Resources(first).Skip(1).ShouldBe([Body("east", "obs-dup"), Body("west", "obs-dup-xref")]);
        Lookups(host).ShouldBe(
            [("east", ShardSearchMethod.PostSearch, "Patient/dup"), ("west", ShardSearchMethod.Get, SearchWorld.EastDupUrl)],
            ignoreOrder: true);
        int seen = host.Shards.Calls.Count;

        SearchResult second = await host.FollowAsync(first.Link("next").ShouldNotBeNull());

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        Parse(second).ShouldBe([("match", SearchWorld.WestDupUrl), ("include", WestObservation)]);
        Resources(second).Skip(1).ShouldBe([Body("west", "obs-dup")]);
        Lookups(host, seen).ShouldBe(
            [("east", ShardSearchMethod.PostSearch, SearchWorld.WestDupUrl), ("west", ShardSearchMethod.Get, "Patient/dup")],
            ignoreOrder: true);
    }

    [Fact]
    public async Task AFullIncludePageKeepsTheFirstSourceCopyAndAddsOneIncompleteOutcome()
    {
        using SearchHost host = Start(s => s.Settings["Federation:Limits:MaxIncludesPerPage"] = "1");

        SearchResult result = await SendAsync(host, false, Paged);

        result.StatusCode.ShouldBe(HttpStatusCode.OK);
        Parse(result).Where(e => e.Mode != "outcome").ShouldBe([("match", SearchWorld.EastDupUrl), ("include", EastObservation)]);
        Codes(result).ShouldBe(["incomplete"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASourceLookupThatCannotFitIsTooCostlyBeforeAnyLookupIsSent(bool post)
    {
        using SearchHost host = Start(s => s.Shards.RequestFits = r => r.Type != ResourceType.Parse("Observation"));

        SearchResult result = await SendAsync(host, post, Paged);

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe("too-costly");
        result.Body.ShouldNotContain("Bundle");
        result.Link("next").ShouldBeNull();
        Lookups(host).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOwnKeyWithNoCertifiedSpellingIsNotSupportedBeforeAnyLookupIsSent(bool post)
    {
        // Own keys are certified only through link base aliases, and no shard registers any, so the planner admits the stage
        // but no lookup can spell the emitted owner.
        using SearchHost host = Start(s => s.Capabilities = AliasOnlyOwnSide());

        SearchResult result = await SendAsync(host, post, Paged);

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe("not-supported");
        result.Body.ShouldNotContain("Bundle");
        result.Link("next").ShouldBeNull();
        Lookups(host).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TooFewRemainingCallsForTheSourceLookupsIsTooCostlyBeforeAnyLookupIsSent(bool post)
    {
        // Two calls in all; the primary page spends one, so the two lookups, which fit their shards, would exceed the rest.
        // The outer meter would refuse a sent lookup too, so only the full call log shows the allowance was honoured.
        using SearchHost host = Start(s => s.Settings["Federation:Limits:BackendCallsPerShard"] = "1");

        SearchResult result = await SendAsync(host, post, Paged);

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe("too-costly");
        result.Body.ShouldNotContain("Bundle");
        result.Link("next").ShouldBeNull();
        host.Shards.Calls.ShouldNotBeEmpty();
        host.Shards.Calls.ShouldAllBe(c => c.Parameters != null && c.Parameters.StartsWith("name=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheRequestDeadlineCancelsAParkedSourceLookupAndStartsNoOther()
    {
        var time = new ManualTimeProvider();
        using SearchHost host = Start(s =>
        {
            s.Time = time;
            s.Settings["Federation:Limits:MaxParallelBackendCalls"] = "1";

            // The primary page is answered before any lookup is sent; from then on every call parks.
            ScriptedShards shards = s.Shards;
            shards.Answered = _ => shards.Hang = true;
        });

        Task<SearchResult> search = host.GetAsync("/Patient?" + Paged);
        await host.Shards.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMinutes(5));
        SearchResult result = await search.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        await host.Shards.ObservedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        result.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
        result.IssueCode.ShouldBe("timeout");
        result.Body.ShouldNotContain("Bundle");
        result.Link("next").ShouldBeNull();
        Lookups(host).ShouldBe([("east", ShardSearchMethod.PostSearch, "Patient/dup")]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APeerSharingTheKeysRedeemsTheNextPageThroughItsOwnDefaultBinding(bool post)
    {
        using var ring = new IsolatedKeyRing();
        using SearchHost issuer = Start(s => s.Protection = ring.CreateProvider());
        using SearchHost peer = Start(s =>
        {
            s.Protection = ring.CreateProvider();
            s.ConfigureServices = services => services.AddSingleton<IShardReadBinding>(new ScriptedReadBinding());
        });
        string next = (await SendAsync(issuer, post, Paged)).Link("next").ShouldNotBeNull();
        int issued = issuer.Shards.Calls.Count;

        SearchResult second = await peer.FollowAsync(next);

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        Parse(second).ShouldBe([("match", SearchWorld.WestDupUrl), ("include", WestObservation)]);
        Resources(second).Skip(1).ShouldBe([Body("west", "obs-dup")]);
        Alternates(second).ShouldBe(
            [SearchWorld.PublicBase + "/shards/p9xm/Patient/dup", SearchWorld.PublicBase + "/shards/p9xm/Observation/obs-dup"]);
        Lookups(peer).ShouldBe(
            [("east", ShardSearchMethod.PostSearch, SearchWorld.WestDupUrl), ("west", ShardSearchMethod.Get, "Patient/dup")],
            ignoreOrder: true);
        issuer.Shards.Calls.Count.ShouldBe(issued);
        peer.Services.GetServices<IRevIncludePageResolver>().ShouldHaveSingleItem().ShouldBeOfType<RevIncludePageResolver>();
    }

    [Fact]
    public async Task AnExplicitHostRegistrationIsTheOnlyResolverThatRunsOnEitherPage()
    {
        var resolver = new ScriptedRevIncludeResolver();
        using SearchHost host = Start(s => s.ConfigureServices = services => services.AddSingleton<IRevIncludePageResolver>(resolver));

        SearchResult first = await SendAsync(host, false, Paged);
        SearchResult second = await host.FollowAsync(first.Link("next").ShouldNotBeNull());

        Parse(first).ShouldBe([("match", SearchWorld.EastDupUrl), ("include", EastObservation)]);
        Parse(second).ShouldBe([("match", SearchWorld.WestDupUrl), ("include", EastObservation)]);
        resolver.Calls.Count.ShouldBe(2);
        Lookups(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task AResolverRegisteredBeforeConfiguredSearchIsTheOnlyBinding()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        foreach ((string key, string value) in SearchWorld.Settings())
        {
            builder.Configuration[key] = value;
        }

        var resolver = new ScriptedRevIncludeResolver();
        builder.Services.AddSingleton<IRevIncludePageResolver>(resolver);
        builder.AddPrimarySearch();
        await using WebApplication app = builder.Build();

        app.Services.GetServices<IRevIncludePageResolver>().ShouldHaveSingleItem().ShouldBeSameAs(resolver);
    }

    private static SearchCapabilities AliasOnlyOwnSide()
    {
        ResourceType patient = ResourceType.Parse("Patient");
        ResourceType observation = ResourceType.Parse("Observation");
        ResourceSearchSupport[] resources =
        [
            new(patient, [new("_id", SearchParamType.Token, null), new("family", SearchParamType.String, null), new("name", SearchParamType.String, null)],
                [], ["Observation:subject"]),
            new(observation, [new("_id", SearchParamType.Token, null), new("subject", SearchParamType.Reference, null)], [], []),
        ];
        var subject = new ReferencePathCertification(new ReferencePath(observation, "subject", patient), ReferencePathOperations.RevIncludeSearch,
            ReferenceSearchForms.LinkBaseAliases, ReferenceSearchForms.CanonicalAbsolute, SearchWorld.Registry.Version, null,
            "Observation?@Observation.subject:Patient");
        var certification = new SearchCertification(
            new Dictionary<SearchParamType, IReadOnlyCollection<string>> { [SearchParamType.String] = ["exact"] },
            [SearchParamType.String, SearchParamType.Token],
            [SearchParamType.String, SearchParamType.Token, SearchParamType.Reference],
            ["Patient?"],
            [subject]);
        return new SearchCapabilities(SearchWorld.Registry,
            SearchWorld.Registry.Shards.Select(s => new ShardSearchCapability(s.Id, resources, certification, "4.0.1")),
            TestSpecifications.R4);
    }

    private static string Body(string shard, string id) => Encoding.UTF8.GetString(SearchWorld.Slice(shard, "Observation", id));

    private static IEnumerable<(string Shard, ShardSearchMethod? Method, string Subjects)> Lookups(SearchHost host, int skip = 0) =>
        host.Shards.Calls.Skip(skip)
            .Where(c => c.Parameters?.StartsWith("subject=", StringComparison.Ordinal) == true)
            .Select(c => (c.Shard, c.Method, Uri.UnescapeDataString(c.Parameters!["subject=".Length..])));

    // A source matches when its literal subject is one of the requested spellings; a Patient matches the page's name filter.
    private static bool Answers(ShardSearchRequest request, SearchWorld.SeedResource seed)
    {
        using var json = JsonDocument.Parse(seed.Json);
        JsonElement root = json.RootElement;
        return seed.Type switch
        {
            "Patient" => root.GetProperty("name")[0].GetProperty("family").GetString() == "Orchid",
            "Observation" => request.Parameters.SingleOrDefault(p => p.Key == "subject") is { } subject
                && Uri.UnescapeDataString(subject.Value).Split(',')
                    .Contains(root.GetProperty("subject").GetProperty("reference").GetString(), StringComparer.Ordinal),
            _ => false,
        };
    }

    private static IEnumerable<(string Mode, string FullUrl)> Parse(SearchResult result) =>
        result.Json.GetProperty("entry").EnumerateArray().Select(e => (
            e.TryGetProperty("search", out JsonElement search) ? search.GetProperty("mode").GetString()! : "none",
            e.GetProperty("fullUrl").GetString()!));

    private static IEnumerable<string> Resources(SearchResult result) => result.Entries.Select(e => e.Resource);

    private static IEnumerable<string?> Alternates(SearchResult result) =>
        result.Json.GetProperty("entry").EnumerateArray().Select(e => e.GetProperty("link").EnumerateArray()
            .Single(l => l.GetProperty("relation").GetString() == "alternate").GetProperty("url").GetString());

    private static IEnumerable<string?> Codes(SearchResult result) =>
        result.Json.GetProperty("entry").EnumerateArray()
            .Where(e => e.GetProperty("search").GetProperty("mode").GetString() == "outcome")
            .Select(e => e.GetProperty("resource").GetProperty("issue")[0].GetProperty("code").GetString());

    private static Task<SearchResult> SendAsync(SearchHost host, bool post, string query) =>
        post ? host.PostFormAsync("/Patient/_search", query) : host.GetAsync("/Patient?" + query);

    private static SearchHost Start(Action<SearchHostSetup>? configure = null) =>
        SearchHost.Start(setup =>
        {
            setup.Capabilities = SearchWorld.Capabilities(revInclude: true);
            setup.Shards.Matches = Answers;
            configure?.Invoke(setup);
        });
}
