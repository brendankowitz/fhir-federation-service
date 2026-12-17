using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Federation.Tests.Integration.Search;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// Owner-qualified writes (vNext V1, write placement HTTP contract): off by default; when enabled, admitted in full
/// (write grant, shard, id, <c>Idempotency-Key</c>, body) and then refused with <c>503</c> before any credential or
/// backend request, because dispatch waits for the mutation ledger (A3).
/// </summary>
public sealed class QualifiedWriteTests
{
    internal const string WriterRole = "Federation.Writer";
    private const string East = "k7q2";
    private const string West = "p9xm";
    private const string Key = "\"7f1c2d9e-key\"";
    private const string PatientBody = """{"resourceType":"Patient","name":[{"family":"Orchid"}]}""";
    private const string DupBody = """{"resourceType":"Patient","id":"dup","name":[{"family":"Orchid"}]}""";

    public static TheoryData<string, string, string?> AdmittedWrites => new()
    {
        { "POST", $"/shards/{East}/Patient", PatientBody },
        { "PUT", $"/shards/{East}/Patient/dup", DupBody },
        { "DELETE", $"/shards/{East}/Patient/dup", null },
    };

    [Theory]
    [MemberData(nameof(AdmittedWrites))]
    public async Task WritesAreDisabledByDefault_EvenWithWriteRolesAndCredentialsConfigured(string method, string path, string? body)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup, enabled: false));

        SearchResult result = await SendAsync(host, method, path, body, Writer(host), Key);

        result.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        result.IssueCode.ShouldBe("not-supported");
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(AdmittedWrites))]
    public async Task AnAdmittedWrite_IsRefusedBecauseNoLedgerIsConfigured_AndReachesNoBackend(string method, string path, string? body)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        SearchResult result = await SendAsync(host, method, path, body, Writer(host), Key);

        result.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        result.IssueCode.ShouldBe("transient");
        result.Body.ShouldContain("mutation ledger is not configured");
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AWriteWithoutACallerToken_Is401()
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        SearchResult result = await SendAsync(host, "POST", $"/shards/{East}/Patient", PatientBody, token: null, Key);

        result.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        result.Challenges.ShouldNotBeEmpty();
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReadGrant_CannotWrite()
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        SearchResult result = await SendAsync(host, "POST", $"/shards/{East}/Patient", PatientBody, host.Token(), Key);

        result.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AWriteGrant_WritesOnlyItsTypes()
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        SearchResult result = await SendAsync(
            host, "POST", $"/shards/{East}/Observation", """{"resourceType":"Observation"}""", Writer(host), Key);

        result.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AWriteGrant_CannotRead()
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        (await host.GetAsync("/Patient?name=Orchid", Writer(host))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await host.GetAsync($"/shards/{East}/Patient/dup", Writer(host))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReaderAndWriter_ReadsThroughItsReadGrantOnly()
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));
        string both = host.IdentityProvider.IssueToken(new SyntheticTokenRequest
        {
            Roles = [SearchWorld.ObservationRole, WriterRole], ObjectId = SearchWorld.CallerObjectId,
        });

        (await host.GetAsync("/Patient?name=Orchid", both)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, "Patient is only written, not read");
        (await host.GetAsync("/Observation?code=oracle-code", both)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(null, "required")]
    [InlineData("k1", "invalid")]
    [InlineData("\"\"", "invalid")]
    [InlineData("\"a\\\"b\"", null)]
    [InlineData("\"tab\there\"", "invalid")]
    [InlineData("\"bad\\x\"", "invalid")]
    [InlineData("\"k1\";p=1", "invalid")]
    public async Task TheIdempotencyKey_IsARequiredStructuredString(string? key, string? issue)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        SearchResult result = await SendAsync(host, "POST", $"/shards/{East}/Patient", PatientBody, Writer(host), key);

        if (issue is null)
        {
            result.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            return;
        }

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe(issue);
    }

    [Fact]
    public async Task AnOverlongOrRepeatedIdempotencyKey_IsInvalid()
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        SearchResult overlong = await SendAsync(host, "POST", $"/shards/{East}/Patient", PatientBody, Writer(host), $"\"{new string('k', 256)}\"");
        using var repeated = Request("POST", $"/shards/{East}/Patient", PatientBody);
        repeated.Headers.TryAddWithoutValidation("Idempotency-Key", ["\"a\"", "\"b\""]);
        SearchResult twice = await host.SendAsync(repeated, Writer(host));

        overlong.IssueCode.ShouldBe("invalid");
        twice.IssueCode.ShouldBe("invalid");
        (await SendAsync(host, "POST", $"/shards/{East}/Patient", PatientBody, Writer(host), $"\"{new string('k', 255)}\""))
            .StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task AShardWithoutAWriteCredential_DoesNotAcceptWrites()
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        using var request = Request("POST", $"/shards/{West}/Patient", PatientBody);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Key);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Writer(host));
        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.ShouldBe(["GET"]);
    }

    [Fact]
    public async Task AnUnknownAlias_IsNotFound()
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        (await SendAsync(host, "POST", "/shards/zz99/Patient", PatientBody, Writer(host), Key)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("PUT", "/shards/k7q2/Patient/dup", """{"resourceType":"Patient","id":"other"}""", HttpStatusCode.BadRequest)]
    [InlineData("PUT", "/shards/k7q2/Patient/dup", """{"resourceType":"Patient"}""", HttpStatusCode.BadRequest)]
    [InlineData("POST", "/shards/k7q2/Patient", """{"resourceType":"Observation"}""", HttpStatusCode.BadRequest)]
    [InlineData("POST", "/shards/k7q2/Patient", """[1]""", HttpStatusCode.BadRequest)]
    [InlineData("POST", "/shards/k7q2/Patient", """{"resourceType":"Patient" """, HttpStatusCode.BadRequest)]
    [InlineData("POST", "/shards/k7q2/Patient", "", HttpStatusCode.BadRequest)]
    [InlineData("PUT", "/shards/k7q2/Patient/a..b!", DupBody, HttpStatusCode.BadRequest)]
    public async Task AnInvalidWrite_IsRefusedAtAdmission(string method, string path, string body, HttpStatusCode status)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        SearchResult result = await SendAsync(host, method, path, body, Writer(host), Key);

        result.StatusCode.ShouldBe(status);
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("If-Match", "W/\"1\"")]
    [InlineData("If-None-Match", "*")]
    [InlineData("If-None-Exist", "identifier=x")]
    [InlineData(null, null)]
    public async Task ConditionalWritesAndWriteParameters_AreNotSupported(string? header, string? value)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));
        using var request = Request("PUT", $"/shards/{East}/Patient/dup" + (header is null ? "?_format=json" : string.Empty), DupBody);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Key);
        if (header is not null)
        {
            request.Headers.TryAddWithoutValidation(header, value);
        }

        SearchResult result = await host.SendAsync(request, Writer(host));

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe("not-supported");
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("POST", "/shards/k7q2/Patient", """{"resourceType":"Patient","resourceType":"Observation"}""")]
    [InlineData("POST", "/shards/k7q2/Patient", """{"resourceType":"Observation","resourceType":"Patient"}""")]
    [InlineData("PUT", "/shards/k7q2/Patient/dup", """{"resourceType":"Patient","id":"dup","id":"other"}""")]
    [InlineData("PUT", "/shards/k7q2/Patient/dup", """{"resourceType":"Patient","id":"other","id":"dup"}""")]
    [InlineData("PUT", "/shards/k7q2/Patient/dup", """{"resourceType":"Patient","id":7}""")]
    public async Task ARepeatedOrMistypedResourceTypeOrId_IsInvalid(string method, string path, string body)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        SearchResult result = await SendAsync(host, method, path, body, Writer(host), Key);

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe("invalid");
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/fhir+xml")]
    [InlineData("application/fhir+json; charset=latin1")]
    public async Task AWriteBodyMustBeFhirJson(string mediaType)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        SearchResult result = await SendAsync(host, "POST", $"/shards/{East}/Patient", PatientBody, Writer(host), Key, mediaType);

        result.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task AnOversizedBody_IsTooLarge()
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));
        string body = """{"resourceType":"Patient","text":{"div":" """ + new string('x', 1024 * 1024) + "\"}}";

        (await SendAsync(host, "POST", $"/shards/{East}/Patient", body, Writer(host), Key)).StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    [Theory]
    [InlineData("POST", "/Patient")]
    [InlineData("PUT", "/Patient/dup")]
    [InlineData("DELETE", "/Patient/dup")]
    public async Task UnqualifiedWrites_StayRefused(string method, string path)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));

        (await SendAsync(host, method, path, PatientBody, Writer(host), Key)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    [Theory]
    [InlineData("PATCH", "/shards/k7q2/Patient/dup", "GET, PUT, DELETE")]
    [InlineData("POST", "/shards/k7q2/Patient/dup", "GET, PUT, DELETE")]
    [InlineData("PUT", "/shards/k7q2/Patient", "GET, POST")]
    [InlineData("DELETE", "/shards/k7q2/Patient", "GET, POST")]
    public async Task WithWritesEnabled_AnUnsupportedMethodNamesTheWritesThePathServes(string method, string path, string allow)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));
        using var request = Request(method, path, PatientBody);

        using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        string.Join(", ", response.Content.Headers.Allow).ShouldBe(allow);
    }

    [Theory]
    [InlineData("Federation:Writes:Enabled", "yes")]
    [InlineData("Federation:Host:WriteRoles:Federation.Reader:0", "Patient")]
    [InlineData("Federation:Host:WriteRoles:Federation.Writer:0", "not a type")]
    public void AnInvalidWriteConfiguration_FailsStartup(string key, string value)
    {
        Should.Throw<Exception>(() =>
        {
            using SearchHost host = SearchHost.Start(setup =>
            {
                Configure(setup);
                setup.Settings[key] = value;
            });
        });
    }

    [Fact]
    public void EnablingWritesWithoutAHost_FailsStartup()
    {
        Should.Throw<Exception>(() =>
        {
            using SearchHost host = SearchHost.Start(setup =>
            {
                setup.Unconfigure();
                setup.WaitForReadiness = false;
                setup.Settings["Federation:Writes:Enabled"] = "true";
            });
        });
    }

    internal static void Configure(SearchHostSetup setup, bool enabled = true)
    {
        if (enabled)
        {
            setup.Settings["Federation:Writes:Enabled"] = "true";
        }

        setup.Settings[$"Federation:Host:WriteRoles:{WriterRole}:0"] = "Patient";
        setup.Settings["Federation:Shards:0:WriteAuth:Type"] = "ManagedIdentity";
        setup.Settings["Federation:Shards:0:WriteAuth:Resource"] = "https://fhir.example";
        setup.Settings["Federation:Shards:0:WriteAuth:ClientId"] = "federation-writer";
    }

    internal static string Writer(SearchHost host) =>
        host.IdentityProvider.IssueToken(new SyntheticTokenRequest { Roles = [WriterRole], ObjectId = SearchWorld.CallerObjectId });

    private static Task<SearchResult> SendAsync(
        SearchHost host, string method, string path, string? body, string? token, string? key, string mediaType = "application/fhir+json")
    {
        HttpRequestMessage request = Request(method, path, body, mediaType);
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        return SendOwnedAsync(host, request, token);
    }

    private static async Task<SearchResult> SendOwnedAsync(SearchHost host, HttpRequestMessage request, string? token)
    {
        using (request)
        {
            return await host.SendAsync(request, token);
        }
    }

    private static HttpRequestMessage Request(string method, string path, string? body, string mediaType = "application/fhir+json")
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        }

        return request;
    }
}
