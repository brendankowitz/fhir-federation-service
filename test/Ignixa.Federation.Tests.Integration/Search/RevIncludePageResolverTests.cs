using System.Net;
using System.Text;
using System.Text.Json;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The production <see cref="RevIncludePageResolver"/>, registered explicitly, behind the real HTTP pipeline. The scripted
/// shards answer a source lookup with the Observations whose literal <c>subject</c> is one of the requested spellings, so an
/// include appears only when the adapter asked the right shard for the right owner.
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
            Action<IServiceCollection>? prior = setup.ConfigureServices;
            setup.ConfigureServices = services =>
            {
                prior?.Invoke(services);
                services.AddSingleton<IRevIncludePageResolver>(sp =>
                    new RevIncludePageResolver(sp.GetRequiredService<IFederationSearchSpecification>()));
            };
        });
}
