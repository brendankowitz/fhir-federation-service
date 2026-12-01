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

    /// <summary>
    /// A request off the FHIR grammar is not ours to refuse: it gets whatever the host's own routes answer, as it did before
    /// any refusal existed. These are the stock results, recorded as (status, Allow). Nearly all of the <c>405</c>s are the
    /// framework rejecting the method of a path shape (<c>/{x}</c>, <c>/{x}/{y}</c>) before it looks at what the segments are.
    /// </summary>
    public static TheoryData<string, string, int, string> OffGrammarRequests
    {
        get
        {
            var cases = new TheoryData<string, string, int, string>();
            string[] writes = ["POST", "PUT", "PATCH", "DELETE"];

            // The shape of a read or a type search: the method is rejected whatever the segments are.
            foreach (string path in new[]
            {
                "/ordinary", "/ordinary/status", "/ordinary/_history", "/ordinary/$op", "/patient", "/patient/dup", "/Patient/bad!",
                "/_history", "/$bad!", "/metadata/x", "/health/other", "/shards", "/shards/k7q2", "/shards/k7q2?_type=Patient",
                "/shards/k7q2/ordinary/status", "/shards/k7q2/ordinary/_search", "/shards/k7q2/ordinary/$op", "/shards/k7q2/Patient/_history",
            })
            {
                foreach (string method in writes)
                {
                    cases.Add(method, path, 405, "GET");
                }
            }

            // POST /_search is the refused system search; the other writes were never routed.
            foreach (string method in new[] { "PUT", "PATCH", "DELETE" })
            {
                cases.Add(method, "/_search", 405, "GET");
            }

            // A literal _search sibling is served by POST, so the other writes are rejected naming both methods.
            foreach (string path in new[] { "/ordinary/_search", "/patient/_search" })
            {
                cases.Add("POST", path, 404, string.Empty);
                foreach (string method in new[] { "PUT", "PATCH", "DELETE" })
                {
                    cases.Add(method, path, 405, "GET,POST");
                }
            }

            // Shapes no route has: nothing matches, whatever the method.
            foreach (string path in new[]
            {
                "/ordinary/status/$op", "/ordinary/status/_history", "/ordinary/status/_history/1", "/a/b/c/d", "/Patient/bad!/$op",
                "/Patient/dup/_history", "/Patient/dup/_history/1", "/shards/k7q2/ordinary/status/$op", "/shards/k7q2/Patient/dup/_history",
            })
            {
                foreach (string method in writes)
                {
                    cases.Add(method, path, 404, string.Empty);
                }
            }

            foreach (string method in new[] { "PUT", "PATCH", "DELETE" })
            {
                cases.Add(method, "/Patient/dup/$everything", 404, string.Empty);
            }

            // A GET of these was never a route.
            foreach (string path in new[]
            {
                "/ordinary", "/ordinary/status", "/ordinary/_search", "/ordinary/status/$op", "/_search", "/$bad!", "/metadata/x", "/health/other", "/shards",
                "/shards/k7q2", "/a/b/c/d", "/patient/dup", "/Patient/_search",
            })
            {
                cases.Add("GET", path, 404, string.Empty);
            }

            // HEAD and OPTIONS are rejected by the same path shapes, and are nothing on the base itself.
            foreach (string method in new[] { "HEAD", "OPTIONS" })
            {
                cases.Add(method, "/ordinary/status", 405, "GET");
                cases.Add(method, "/shards/k7q2", 405, "GET");
                cases.Add(method, "/shards/k7q2?_type=Patient", 405, "GET");
                cases.Add(method, "/ordinary/status/$op", 404, string.Empty);
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(OffGrammarRequests))]
    public async Task OffGrammarRequest_KeepsTheHostsOwnStatusAndAllow_WithAnEmptyBody(string method, string path, int status, string allow)
    {
        using SearchHost host = SearchHost.Start();

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        ((int)response.StatusCode).ShouldBe(status, $"{method} {path}");
        string[] allowed = [.. response.Content.Headers.Allow];
        string.Join(',', allowed).ShouldBe(allow, $"{method} {path}");
        response.Content.Headers.ContentType.ShouldBeNull($"{method} {path}");
        (await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty($"{method} {path}");
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task HealthEndpoints_AnswerEveryMethod_AsBefore(string path)
    {
        using SearchHost host = SearchHost.Start();

        foreach (string method in new[] { "GET", "POST", "PUT", "PATCH", "DELETE" })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{method} {path}");
        }
    }

    [Theory]
    [InlineData(true, "/Health/live", "/health/live")]
    [InlineData(true, "/HEALTH/ready", "/health/ready")]
    [InlineData(true, "/Health/Live", "/health/live")]
    [InlineData(true, "/Health/live/_history", "/health/live/_history")]
    [InlineData(true, "/Health/live/$op", "/health/live/$op")]
    [InlineData(true, "/Health/ready/_history/1", "/health/ready/_history/1")]
    [InlineData(false, "/Health/live", "/health/live")]
    [InlineData(false, "/HEALTH/ready", "/health/ready")]
    [InlineData(false, "/Health/ready/", "/health/ready/")]
    [InlineData(false, "/Health/live/_history", "/health/live/_history")]
    [InlineData(false, "/Health/live/$op", "/health/live/$op")]
    [InlineData(false, "/Health/ready/_history/1", "/health/ready/_history/1")]
    public async Task HealthPaths_KeepTheirCaseInsensitiveRoutes_WhateverTheSpelling(bool configured, string path, string reference)
    {
        using SearchHost host = configured ? SearchHost.Start() : SearchHost.Start(setup => setup.Unconfigure());

        foreach (string method in new[] { "GET", "POST", "PUT", "PATCH", "DELETE" })
        {
            (int Status, string Allow, string? Type, byte[] Body) expected = await SendAsync(method, reference);
            (int Status, string Allow, string? Type, byte[] Body) actual = await SendAsync(method, path);

            actual.Status.ShouldBe(expected.Status, $"{method} {path} configured={configured}");
            actual.Allow.ShouldBe(expected.Allow, $"{method} {path} configured={configured}");
            actual.Type.ShouldBe(expected.Type, $"{method} {path} configured={configured}");
            actual.Body.ShouldBe(expected.Body, $"{method} {path} configured={configured}");
        }

        host.Shards.Calls.ShouldBeEmpty();

        async Task<(int, string, string?, byte[])> SendAsync(string method, string target)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), target);
            using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
            return (
                (int)response.StatusCode,
                string.Join(',', response.Content.Headers.Allow),
                response.Content.Headers.ContentType?.ToString(),
                await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        }
    }

    [Theory]
    [InlineData("POST", "/Health/other")]
    [InlineData("PUT", "/Health/liver")]
    [InlineData("DELETE", "/Health/live2")]
    public async Task ResourcesNamedLikeTheHealthPaths_AreStillRefused(string method, string path)
    {
        using SearchHost host = SearchHost.Start();

        await AssertRefusedAsync(host, new HttpMethod(method), path, HttpStatusCode.MethodNotAllowed, allow: ["GET"]);
    }

    [Theory]
    [InlineData("POST", "/")]
    [InlineData("PUT", "/")]
    [InlineData("PATCH", "/")]
    [InlineData("DELETE", "/")]
    [InlineData("HEAD", "/")]
    [InlineData("OPTIONS", "/")]
    [InlineData("HEAD", "/?_type=Patient")]
    [InlineData("POST", "/?_type=Patient")]
    public async Task NonGetRequestsToTheBase_StayNotFound_WithoutAllow(string method, string path)
    {
        using SearchHost host = SearchHost.Start();

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"{method} {path}");
        response.Content.Headers.Allow.ShouldBeEmpty();
        response.Headers.Contains("Allow").ShouldBeFalse();
        host.Shards.Calls.ShouldBeEmpty();
    }

    private const string BatchBundle =
        """{"resourceType":"Bundle","type":"batch","entry":[{"request":{"method":"GET","url":"Patient/dup"}}]}""";

    private const string TransactionBundle =
        """{"resourceType":"Bundle","type":"transaction","entry":[{"request":{"method":"GET","url":"Patient/dup"}}]}""";

    [Theory]
    [InlineData(BatchBundle, "application/fhir+json")]
    [InlineData(TransactionBundle, "application/fhir+json")]
    [InlineData(BatchBundle, "application/fhir+json; charset=utf-8")]
    [InlineData(TransactionBundle, "application/fhir+json; fhirVersion=4.0")]
    [InlineData(TransactionBundle, "APPLICATION/FHIR+JSON;charset=utf-8;fhirVersion=4.0")]
    public async Task RootFhirJsonPost_IsRefusedLocally_WithoutReadingTheBundle(string bundle, string contentType)
    {
        using SearchHost host = SearchHost.Start();
        using var content = new StringContent(bundle);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);

        await AssertRefusedAsync(host, HttpMethod.Post, "/", HttpStatusCode.NotImplemented, allow: [], content);
    }

    [Theory]
    [InlineData("application/fhir+json")]
    [InlineData("application/fhir+json; charset=utf-8")]
    [InlineData("APPLICATION/FHIR+JSON;fhirVersion=4.0")]
    public async Task RootFhirJsonPost_WithAnExplicitlyEmptyBody_StaysNotFound(string contentType)
    {
        using SearchHost host = SearchHost.Start();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/") { Content = new StringContent(string.Empty) };
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
        request.Content.Headers.ContentLength.ShouldBe(0);
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        response.Content.Headers.Allow.ShouldBeEmpty();
        response.Content.Headers.ContentType.ShouldBeNull();
        (await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(BatchBundle)]
    [InlineData(TransactionBundle)]
    public async Task RootFhirJsonPost_OfUnknownLength_IsRefusedLocally(string bundle)
    {
        using SearchHost host = SearchHost.Start();
        using var content = new UnknownLengthContent(System.Text.Encoding.UTF8.GetBytes(bundle));
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/fhir+json; charset=utf-8");
        content.Headers.ContentLength.ShouldBeNull();

        await AssertRefusedAsync(host, HttpMethod.Post, "/", HttpStatusCode.NotImplemented, allow: [], content);
    }

    /// <summary>A body whose size is not known up front, as a chunked request has: it sends no <c>Content-Length</c>.</summary>
    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes, TestContext.Current.CancellationToken).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task RootFhirJsonPost_IsRefused_EvenWhenTheBodyIsNotABundle()
    {
        using SearchHost host = SearchHost.Start();
        using var content = new StringContent("this is not json", System.Text.Encoding.UTF8, "application/fhir+json");

        await AssertRefusedAsync(host, HttpMethod.Post, "/", HttpStatusCode.NotImplemented, allow: [], content);
    }

    [Theory]
    [InlineData("/", "application/json")]
    [InlineData("/", "application/fhir+xml")]
    [InlineData("/", "text/plain")]
    [InlineData("/", "application/fhir+jsonx")]
    [InlineData("/", "application/x-www-form-urlencoded")]
    [InlineData("/?_type=Patient", "application/json")]
    [InlineData("/shards/k7q2", "application/fhir+json")]
    [InlineData("/ordinary/status", "application/fhir+json")]
    [InlineData("/ordinary", "application/fhir+json")]
    [InlineData("/health/live", "application/fhir+json")]
    public async Task OtherPostsWithABundleBody_KeepTheirStockResult(string path, string contentType)
    {
        using SearchHost host = SearchHost.Start();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(BatchBundle, System.Text.Encoding.UTF8, "text/plain"),
        };
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        (int Status, string Allow) expected = path switch
        {
            "/" or "/?_type=Patient" => (404, string.Empty),
            "/health/live" => (200, string.Empty),
            _ => (405, "GET"),
        };
        ((int)response.StatusCode).ShouldBe(expected.Status, $"POST {path} {contentType}");
        string.Join(',', response.Content.Headers.Allow).ShouldBe(expected.Allow, $"POST {path} {contentType}");
        if (expected.Status != 200)
        {
            response.Content.Headers.ContentType.ShouldBeNull($"POST {path} {contentType}");
            (await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();
        }

        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("GET")]
    public async Task RootFhirJsonRequestsOtherThanPost_StayNotFound(string method)
    {
        using SearchHost host = SearchHost.Start();
        using var request = new HttpRequestMessage(new HttpMethod(method), "/")
        {
            Content = new StringContent(BatchBundle, System.Text.Encoding.UTF8, "application/fhir+json"),
        };
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        response.Content.Headers.Allow.ShouldBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("GET", "//?_type=Patient")]
    [InlineData("GET", "//")]
    [InlineData("POST", "//")]
    [InlineData("POST", "//?_type=Patient")]
    [InlineData("GET", "///?_type=Patient")]
    [InlineData("POST", "///")]
    public async Task MalformedBasePaths_StayNotFound_AsTheyAlwaysWere(string method, string path)
    {
        using SearchHost host = SearchHost.Start();

        // An absolute URI, so that the client sends exactly this path instead of reading // as a host.
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri("http://localhost" + path))
        {
            Content = method == "POST" ? new StringContent(BatchBundle, System.Text.Encoding.UTF8, "application/fhir+json") : null,
        };
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"{method} {path}");
        response.Content.Headers.Allow.ShouldBeEmpty();
        response.Content.Headers.ContentType.ShouldBeNull();
        (await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();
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
        SearchHost host, HttpMethod method, string path, HttpStatusCode status, string[] allow, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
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
