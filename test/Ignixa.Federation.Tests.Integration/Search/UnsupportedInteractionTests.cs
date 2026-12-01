using System.Net;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The interactions the federation refuses without doing any work (design spec §5): system and shard-scoped search,
/// versioned reads, history and operations answer 501, and writes answer 405 with the methods the path does serve. Every
/// refusal is public, fixed text, and never reaches the budget, the registry, authentication or a shard.
/// </summary>
public sealed class UnsupportedInteractionTests
{
    private const string Alias = "k7q2";

    public static TheoryData<string> NotImplementedGets =>
    [
        "/?_type=Patient",
        "/?_type=",
        "/?name=Orchid&_type=Patient,Observation",
        $"/shards/{Alias}?_type=Patient",
        "/_history",
        $"/shards/{Alias}/_history",
        "/Patient/_history",
        "/Patient/_history?_count=5",
        $"/shards/{Alias}/Patient/_history",
        "/Patient/dup/_history",
        $"/shards/{Alias}/Patient/dup/_history",
        "/Patient/dup/_history/1",
        $"/shards/{Alias}/Patient/dup/_history/1",
        $"/shards/{Alias}/Patient",
        $"/shards/{Alias}/Patient?name=Orchid",
        $"/shards/{Alias}/Observation?code=x&_count=1",
        "/$export",
        "/$meta-add",
        $"/shards/{Alias}/$export",
        "/Patient/$everything",
        "/Patient/$validate?mode=create",
        $"/shards/{Alias}/Patient/$everything",
        "/Patient/dup/$everything",
        "/Patient/dup/$validate",
        $"/shards/{Alias}/Patient/dup/$everything",
    ];

    public static TheoryData<string> NotImplementedPosts =>
    [
        "/_search",
        $"/shards/{Alias}/_search",
        $"/shards/{Alias}/Patient/_search",
        "/$export",
        $"/shards/{Alias}/$export",
        "/Patient/$validate",
        $"/shards/{Alias}/Patient/$validate",
        "/Patient/dup/$validate",
        $"/shards/{Alias}/Patient/dup/$validate",
    ];

    public static TheoryData<string, string, string> MethodsNotAllowed
    {
        get
        {
            var cases = new TheoryData<string, string, string>();
            foreach (string path in new[] { "/Patient", $"/shards/{Alias}/Patient", "/Patient/dup", $"/shards/{Alias}/Patient/dup" })
            {
                foreach (string method in new[] { "POST", "PUT", "PATCH", "DELETE" })
                {
                    cases.Add(method, path, "GET");
                }
            }

            return cases;
        }
    }

    public static TheoryData<string> NotFound =>
    [
        "/",
        "/?_format=json",
        "/?_typed=Patient",
        $"/shards/{Alias}",
        $"/shards/{Alias}?_format=json",
        "/_history/dup",
        "/patient/_history",
        "/Patient/_histor",
        "/Patient/dup/_history/bad!",
        "/Patient/dup/_history/1/extra",
        "/Patient/dup/_historyx",
        "/$",
        "/$bad!",
        "/Patient/$",
        "/Patient/dup/$",
        "/Patient/dup/other",
        "/patient/$everything",
        "/Patient/bad!/$everything",
        $"/shards/{Alias}/patient",
        $"/shards/{Alias}/patient/_history",
        $"/shards/{Alias}/Patient/dup/_history/1/extra",
        "/shards",
        "/shards/",
    ];

    [Theory]
    [MemberData(nameof(NotImplementedGets))]
    public async Task GetOfAnUnsupportedInteraction_Is501_WithoutAuthenticationOrAnyShardCall(string path)
    {
        using SearchHost host = SearchHost.Start();

        await AssertRefusedAsync(host, HttpMethod.Get, path, HttpStatusCode.NotImplemented, allow: []);
    }

    [Theory]
    [MemberData(nameof(NotImplementedPosts))]
    public async Task PostOfAnUnsupportedInteraction_Is501_WithoutReadingTheBodyOrCallingAShard(string path)
    {
        using SearchHost host = SearchHost.Start();

        await AssertRefusedAsync(host, HttpMethod.Post, path, HttpStatusCode.NotImplemented, allow: []);
    }

    [Theory]
    [InlineData("/Patient/$validate")]
    [InlineData("/Patient/dup/$validate")]
    [InlineData("/$export")]
    public async Task PostOfAnOperation_IsRefusedWhateverTheBodyOrMediaType(string path)
    {
        using SearchHost host = SearchHost.Start();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent("{\"resourceType\":\"Parameters\"}", System.Text.Encoding.UTF8, "application/fhir+json"),
        };

        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotImplemented);
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(MethodsNotAllowed))]
    public async Task WriteOfAPath_Is405_AndAllowNamesOnlyTheMethodsThePathServes(string method, string path, string allowed)
    {
        using SearchHost host = SearchHost.Start();

        await AssertRefusedAsync(host, new HttpMethod(method), path, HttpStatusCode.MethodNotAllowed, allow: [allowed]);
    }

    [Theory]
    [InlineData("/$export")]
    [InlineData("/Patient/$everything")]
    [InlineData("/Patient/dup/$everything")]
    [InlineData("/shards/k7q2/Patient/dup/$everything")]
    public async Task WriteOfAnOperationPath_IsNeverDispatched(string path)
    {
        using SearchHost host = SearchHost.Start();

        using var request = new HttpRequestMessage(HttpMethod.Put, path);
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBeOneOf(HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed);
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("POST", "/metadata", "GET")]
    [InlineData("PUT", "/metadata", "GET")]
    [InlineData("PATCH", "/metadata", "GET")]
    [InlineData("DELETE", "/metadata", "GET")]
    [InlineData("PUT", "/Patient/_search", "POST")]
    [InlineData("PATCH", "/Patient/_search", "POST")]
    [InlineData("DELETE", "/Patient/_search", "POST")]
    [InlineData("PUT", "/shards/k7q2/Patient/_search", "POST")]
    public async Task WriteOfALiteralSiblingRoute_Is405_AndAllowNamesOnlyTheMethodsItServes(string method, string path, string allowed)
    {
        using SearchHost host = SearchHost.Start();

        await AssertRefusedAsync(host, new HttpMethod(method), path, HttpStatusCode.MethodNotAllowed, allow: [allowed]);
    }

    [Theory]
    [MemberData(nameof(NotFound))]
    public async Task UnrelatedOrMalformedGet_StaysNotFound(string path)
    {
        using SearchHost host = SearchHost.Start();

        using HttpResponseMessage response = await host.Client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("POST", "/")]
    [InlineData("PUT", "/")]
    [InlineData("DELETE", "/")]
    [InlineData("HEAD", "/")]
    [InlineData("OPTIONS", "/")]
    [InlineData("HEAD", "/?_type=Patient")]
    [InlineData("POST", "/shards/k7q2")]
    [InlineData("HEAD", "/shards/k7q2")]
    [InlineData("OPTIONS", "/shards/k7q2")]
    [InlineData("HEAD", "/shards/k7q2?_type=Patient")]
    public async Task NonGetRootRequests_StayNotFound_WithoutAllow(string method, string path)
    {
        using SearchHost host = SearchHost.Start();

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"{method} {path}");
        response.Content.Headers.Allow.ShouldBeEmpty();
        response.Headers.Contains("Allow").ShouldBeFalse();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ExistingRoutes_KeepTheirMeaning()
    {
        using SearchHost host = SearchHost.Start();

        SearchResult read = await host.GetAsync("/Patient/dup", token: null);
        read.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        read.IssueCode.ShouldBe("invalid");

        SearchResult proxied = await host.GetAsync($"/shards/{Alias}/Patient/dup", token: null);
        proxied.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        SearchResult search = await host.GetAsync("/Patient?name=Orchid");
        search.StatusCode.ShouldBe(HttpStatusCode.OK);
        search.Json.GetProperty("resourceType").GetString().ShouldBe("Bundle");

        SearchResult posted = await host.PostFormAsync("/Patient/_search", "name=Orchid");
        posted.StatusCode.ShouldBe(HttpStatusCode.OK);
        posted.Json.GetProperty("resourceType").GetString().ShouldBe("Bundle");

        SearchResult metadata = await host.GetAsync("/metadata", token: null);
        metadata.StatusCode.ShouldBe(HttpStatusCode.OK);
        metadata.Json.GetProperty("resourceType").GetString().ShouldBe("CapabilityStatement");

        // A _type on the metadata route is not a system search.
        SearchResult typed = await host.GetAsync("/metadata?_type=Patient", token: null);
        typed.StatusCode.ShouldBe(HttpStatusCode.OK);
        typed.Json.GetProperty("resourceType").GetString().ShouldBe("CapabilityStatement");

        SearchResult live = await host.GetAsync("/health/live", token: null);
        live.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task HistoryAndSearchSegments_AreNeverTakenForIds()
    {
        using SearchHost host = SearchHost.Start();

        // _history is refused rather than read (400 ambiguous) or proxied (401) as if it were an id.
        (await host.GetAsync("/Patient/_history", token: null)).StatusCode.ShouldBe(HttpStatusCode.NotImplemented);
        (await host.GetAsync($"/shards/{Alias}/Patient/_history", token: null)).StatusCode.ShouldBe(HttpStatusCode.NotImplemented);

        // A GET of _search is not a search and not an id; it stays a non-route, as before.
        using HttpResponseMessage getSearch = await host.Client.GetAsync(new Uri("/Patient/_search", UriKind.Relative), TestContext.Current.CancellationToken);
        getSearch.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ColdAndUnconfiguredHosts_RefuseTheSameWay_WithoutTheCapabilityView()
    {
        using SearchHost cold = SearchHost.Start(setup =>
        {
            setup.Capabilities = null;
            setup.RegisterTransport = false;
            setup.WaitForReadiness = false;
        });
        using SearchHost unconfigured = SearchHost.Start(setup => setup.Unconfigure());

        foreach (SearchHost host in new[] { cold, unconfigured })
        {
            await AssertRefusedAsync(host, HttpMethod.Get, "/?_type=Patient", HttpStatusCode.NotImplemented, allow: []);
            await AssertRefusedAsync(host, HttpMethod.Get, "/Patient/dup/_history/1", HttpStatusCode.NotImplemented, allow: []);
            await AssertRefusedAsync(host, HttpMethod.Post, "/Patient/$validate", HttpStatusCode.NotImplemented, allow: []);
            await AssertRefusedAsync(host, HttpMethod.Put, "/Patient/dup", HttpStatusCode.MethodNotAllowed, allow: ["GET"]);
            await AssertRefusedAsync(host, HttpMethod.Post, "/Patient", HttpStatusCode.MethodNotAllowed, allow: ["GET"]);
        }

        // The health endpoints keep their meaning on a cold host.
        (await cold.GetAsync("/health/live", token: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await cold.GetAsync("/health/ready", token: null)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    private static async Task AssertRefusedAsync(
        SearchHost host, HttpMethod method, string path, HttpStatusCode status, string[] allow)
    {
        using var request = new HttpRequestMessage(method, path);
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        string[] allowed = [.. response.Content.Headers.Allow];
        SearchResult result = await SearchResult.ReadAsync(response);

        result.StatusCode.ShouldBe(status, $"{method} {path}");
        allowed.ShouldBe(allow, $"{method} {path}");
        result.MediaType.ShouldBe("application/fhir+json");
        result.Charset.ShouldBe("utf-8");
        result.IssueCode.ShouldBe("not-supported");
        result.Challenges.ShouldBeEmpty();
        result.Json.GetProperty("issue").GetArrayLength().ShouldBe(1);
        string diagnostics = result.Json.GetProperty("issue")[0].GetProperty("diagnostics").GetString()!;
        diagnostics.ShouldNotBeNullOrWhiteSpace();
        diagnostics.ShouldNotContain(Alias);
        diagnostics.ShouldNotContain("Patient");
        diagnostics.ShouldNotContain("dup");
        host.Shards.Calls.ShouldBeEmpty();
    }
}
