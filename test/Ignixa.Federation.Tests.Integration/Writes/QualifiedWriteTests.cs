using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.Options;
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
    [InlineData("PUT", "ixfed-s-0123456789abcdef0123456789abcdef")]
    [InlineData("PUT", "ixfed-m-0123456789abcdef0123456789abcdef")]
    [InlineData("PUT", "IXFED-S-0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("PUT", "ixfed-anything")]
    [InlineData("DELETE", "ixfed-s-0123456789abcdef0123456789abcdef")]
    [InlineData("DELETE", "ixfed-m-0123456789abcdef0123456789abcdef")]
    [InlineData("DELETE", "IXFED-S-0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("DELETE", "ixfed-anything")]
    public async Task AReservedId_IsInvalid_BeforeTheIdempotencyKeyIsRead(string method, string id)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));
        string? body = method == "PUT" ? $$"""{"resourceType":"Patient","id":"{{id}}"}""" : null;
        string? invalidBody = method == "PUT" ? """{"resourceType":"Patient","id":"a..b!"}""" : null;

        // No Idempotency-Key: a missing key is 400 `required`, so `invalid` shows the id was refused first.
        SearchResult result = await SendAsync(host, method, $"/shards/{East}/Patient/{id}", body, Writer(host), key: null);
        SearchResult invalid = await SendAsync(host, method, $"/shards/{East}/Patient/a..b!", invalidBody, Writer(host), key: null);

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        result.IssueCode.ShouldBe("invalid");
        result.Body.ShouldContain("The resource id is not valid.");
        result.Body.ShouldBe(invalid.Body);
        host.Shards.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("If-Match", "W/\"1\"")]
    [InlineData("If-None-Match", "*")]
    [InlineData("If-None-Exist", "identifier=x")]
    [InlineData("If-Unmodified-Since", "Tue, 15 Dec 2026 00:00:00 GMT")]
    [InlineData("If-Modified-Since", "Tue, 15 Dec 2026 00:00:00 GMT")]
    [InlineData("If-Range", "W/\"1\"")]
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

    /// <summary>
    /// A charset parameter is compared after RFC 9110 quoted-string unescaping (section 5.6.4): the quotes and any backslash
    /// escapes are removed, and the value is compared ignoring case, so quoted and unquoted UTF-8 are the same parameter.
    /// </summary>
    [Theory]
    [InlineData("application/fhir+json", HttpStatusCode.ServiceUnavailable)]
    [InlineData("application/fhir+json; charset=utf-8", HttpStatusCode.ServiceUnavailable)]
    [InlineData("application/fhir+json; charset=UTF-8", HttpStatusCode.ServiceUnavailable)]
    [InlineData("application/fhir+json; charset=\"utf-8\"", HttpStatusCode.ServiceUnavailable)]
    [InlineData("application/fhir+json;charset=\"UTF-8\"", HttpStatusCode.ServiceUnavailable)]
    [InlineData("application/fhir+json; charset=\"utf\\-8\"", HttpStatusCode.ServiceUnavailable)]
    [InlineData("application/fhir+json; charset=\"latin1\"", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("application/fhir+json; charset=\"utf-16\"", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("application/fhir+json; charset=\"utf-8 \"", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("application/fhir+json; charset=\"utf-8\"; fhirVersion=4.0", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("application/fhir+json; charset=\"\"", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("application/fhir+json; charset=utf-8; charset=utf-8", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("application/fhir+json; charset=\"utf-8\"; charset=utf-8", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("application/fhir+json; charset=utf-8; CHARSET=\"UTF-8\"", HttpStatusCode.UnsupportedMediaType)]
    public async Task TheCharsetParameter_IsComparedAfterUnquoting(string contentType, HttpStatusCode status)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/shards/{East}/Patient")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(PatientBody)),
        };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType).ShouldBeTrue();
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Key);

        SearchResult result = await host.SendAsync(request, Writer(host));

        result.StatusCode.ShouldBe(status, contentType);
        host.Shards.Calls.ShouldBeEmpty();
    }

    public static TheoryData<string, string, byte[]> UndecodableBodies => new()
    {
        { "an invalid UTF-8 byte in a string the path never decodes", "POST", Bytes("""{"resourceType":"Patient","text":{"div":"a""", [0xFF], "\"}}") },
        { "an invalid UTF-8 byte in the resource type", "POST", Bytes("""{"resourceType":"Pat""", [0xC3, 0x28], "ient\"}") },
        { "a truncated UTF-8 sequence in a member name", "POST", Bytes("{\"resourceType\":\"Patient\",\"", [0xE2, 0x82], "\":1}") },
        { "an escaped lone high surrogate in the resource type", "POST", Bytes("""{"resourceType":"Patie\uD800"}""") },
        { "an escaped lone low surrogate in the id", "PUT", Bytes("""{"resourceType":"Patient","id":"\uDC00"}""") },
        { "an escaped lone surrogate in a member name", "POST", Bytes("""{"\uD800":1,"resourceType":"Patient"}""") },
        { "an escaped lone surrogate in a later member name", "PUT", Bytes("""{"resourceType":"Patient","id":"dup","x\uDBFF":1}""") },
    };

    /// <summary>
    /// A body that is not valid UTF-8, or whose decoded member names, <c>resourceType</c> or <c>id</c> are not valid
    /// UTF-16 (an escaped lone surrogate), is refused as invalid at admission, never surfaced as a server error.
    /// </summary>
    [Theory]
    [MemberData(nameof(UndecodableBodies))]
    public async Task ABodyThatCannotBeDecoded_IsInvalid(string because, string method, byte[] body)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));
        using var request = new HttpRequestMessage(new HttpMethod(method), method == "PUT" ? $"/shards/{East}/Patient/dup" : $"/shards/{East}/Patient")
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/fhir+json");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Key);

        SearchResult result = await host.SendAsync(request, Writer(host));

        result.StatusCode.ShouldBe(HttpStatusCode.BadRequest, because);
        result.IssueCode.ShouldBe("invalid", because);
        host.Shards.Calls.ShouldBeEmpty();
    }

    /// <summary>
    /// A body of unknown length (chunked, no <c>Content-Length</c>) is read at most one byte past the limit: one byte over
    /// is refused as too long without reaching any backend, and a body of exactly the limit is not refused for size.
    /// </summary>
    [Theory]
    [InlineData(1, HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(4096, HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(0, HttpStatusCode.ServiceUnavailable)]
    public async Task AnUnknownLengthBody_IsLimitedWhileItIsRead(int bytesOverTheLimit, HttpStatusCode status)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup));
        byte[] body = PaddedPatient(Api.Writes.QualifiedWrites.MaxBodyBytes + bytesOverTheLimit);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/shards/{East}/Patient") { Content = new UnknownLengthContent(body) };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/fhir+json");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Key);
        request.Content.Headers.ContentLength.ShouldBeNull("the body must be sent without a declared length");

        SearchResult result = await host.SendAsync(request, Writer(host));

        result.StatusCode.ShouldBe(status);
        if (status == HttpStatusCode.RequestEntityTooLarge)
        {
            result.IssueCode.ShouldBe("too-long");
        }

        host.Shards.Calls.ShouldBeEmpty();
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

    public static TheoryData<string, string[]> StaleWriteSettings => new()
    {
        { "a role in both Roles and WriteRoles", [$"Federation:Host:WriteRoles:{SearchWorld.ReaderRole}:0=Patient"] },
        { "a WriteRoles type that does not parse", [$"Federation:Host:WriteRoles:{WriterRole}:0=not a type"] },
        { "an empty WriteRoles role", [$"Federation:Host:WriteRoles:{WriterRole}="] },
        { "a WriteAuth of an unknown type", ["Federation:Shards:0:WriteAuth:Type=Bogus", "Federation:Shards:0:WriteAuth:Resource=https://fhir.example"] },
        { "an incomplete WriteAuth", ["Federation:Shards:1:WriteAuth:Type=ClientCredentials"] },
        { "a WriteAuth naming the read principal", ["Federation:Shards:0:WriteAuth:Type=ManagedIdentity", "Federation:Shards:0:WriteAuth:Resource=https://other.example"] },
        { "an object-shaped WriteAuth field", ["Federation:Shards:0:WriteAuth:Type=ManagedIdentity", "Federation:Shards:0:WriteAuth:ClientId:Value=writer"] },
        { "an array-shaped WriteAuth field", ["Federation:Shards:1:WriteAuth:Type:0=ManagedIdentity", "Federation:Shards:1:WriteAuth:Resource:1=x"] },
        { "a WriteAuth with nested sections", ["Federation:Shards:0:WriteAuth:ClientId:a:b=c", "Federation:Shards:1:WriteAuth:TenantId:x=y"] },
    };

    /// <summary>
    /// With writes disabled, write-only settings are inert: the host starts, installs the same read view (the configured
    /// registry must match the certified one, so a version change would leave it unready) and answers reads byte for byte
    /// as a host without them. Enabled, the same settings fail startup (<see cref="AnInvalidWriteConfiguration_FailsStartup"/>).
    /// </summary>
    [Theory]
    [MemberData(nameof(StaleWriteSettings))]
    public async Task WithWritesDisabled_StaleWriteSettings_DoNotAffectTheReadPath(string because, string[] settings)
    {
        using SearchHost clean = SearchHost.Start();
        using SearchHost stale = SearchHost.Start(setup =>
        {
            foreach (string setting in settings)
            {
                string[] pair = setting.Split('=', 2);
                setup.Settings[pair[0]] = pair[1];
            }
        });

        foreach (string path in new[] { "/Observation?code=oracle-code", $"/shards/{East}/Patient/dup", "/metadata" })
        {
            SearchResult expected = await clean.GetAsync(path, clean.Token());
            SearchResult actual = await stale.GetAsync(path, stale.Token());
            actual.StatusCode.ShouldBe(expected.StatusCode, $"{because}: {path}");
            WithoutDate(actual.Body).ShouldBe(WithoutDate(expected.Body), $"{because}: {path}");
        }

        (await clean.GetAsync("/Observation?code=oracle-code", clean.Token())).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(stale, "POST", $"/shards/{East}/Patient", PatientBody, Writer(stale), Key)).StatusCode
            .ShouldBe(HttpStatusCode.MethodNotAllowed, because);
    }

    /// <summary>Shard 0 reads as the host's system-assigned identity; the same identity for another audience is not a separate writer.</summary>
    [Fact]
    public void EnabledWithAWriteAuthNamingTheReadPrincipal_FailsStartup()
    {
        Should.Throw<Exception>(() =>
        {
            using SearchHost host = SearchHost.Start(setup =>
            {
                Configure(setup);
                setup.Settings.Remove("Federation:Shards:0:WriteAuth:ClientId");
                setup.Settings["Federation:Shards:0:WriteAuth:Resource"] = "https://other.example";
            });
        });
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

    /// <summary>
    /// With no seed view the host starts cold and builds no registry until a view is prepared, so the write-credential pairs
    /// are checked at startup itself when writes are enabled, from configuration alone (no credential is acquired).
    /// </summary>
    [Fact]
    public void ColdStartup_WithWritesEnabledAndAWriteAuthNamingTheReadPrincipal_Fails()
    {
        OptionsValidationException failure = Should.Throw<OptionsValidationException>(() =>
        {
            using SearchHost host = SearchHost.Start(setup =>
            {
                Configure(setup);
                setup.Capabilities = null;
                setup.WaitForReadiness = false;
                setup.Settings.Remove("Federation:Shards:0:WriteAuth:ClientId");
                setup.Settings["Federation:Shards:0:WriteAuth:Resource"] = "https://other.example";
            });
        });

        Chain(failure).ShouldContain(e => e.Message.Contains("Federation:Shards:0:WriteAuth: must name a different principal from Auth.", StringComparison.Ordinal));
    }

    [Fact]
    public void ColdStartup_WithWritesDisabled_IgnoresTheSameWriteAuth()
    {
        using SearchHost host = SearchHost.Start(setup =>
        {
            Configure(setup, enabled: false);
            setup.Capabilities = null;
            setup.WaitForReadiness = false;
            setup.Settings.Remove("Federation:Shards:0:WriteAuth:ClientId");
        });

        host.Shards.Calls.ShouldBeEmpty();
    }

    /// <summary>
    /// Write-only settings never make a host a read host: a <c>Federation:Host</c> holding only <c>WriteRoles</c>, with writes
    /// off, is an unconfigured host exactly as without it. Partial read settings are still refused.
    /// </summary>
    [Fact]
    public async Task WithWritesDisabled_AHostSectionWithOnlyWriteRoles_IsNotAReadHost()
    {
        using SearchHost bare = SearchHost.Start(setup =>
        {
            setup.Unconfigure();
            setup.WaitForReadiness = false;
        });
        using SearchHost stale = SearchHost.Start(setup =>
        {
            setup.Unconfigure();
            setup.WaitForReadiness = false;
            setup.Settings[$"Federation:Host:WriteRoles:{WriterRole}:0"] = "Patient";
        });

        foreach (string path in new[] { "/Patient?name=Orchid", "/health/ready", "/metadata" })
        {
            using HttpResponseMessage expected = await bare.Client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
            using HttpResponseMessage actual = await stale.Client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
            actual.StatusCode.ShouldBe(expected.StatusCode, path);
            (await actual.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
                .ShouldBe(await expected.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), path);
        }
    }

    [Theory]
    [InlineData("Federation:Host:Audience", "federation")]
    [InlineData("Federation:Host:PublicBaseUrl", "https://fhir.example.test/federation")]
    public void APartialReadHostSection_StillFailsStartup(string key, string value)
    {
        Should.Throw<Exception>(() =>
        {
            using SearchHost host = SearchHost.Start(setup =>
            {
                setup.Unconfigure();
                setup.WaitForReadiness = false;
                setup.Settings[$"Federation:Host:WriteRoles:{WriterRole}:0"] = "Patient";
                setup.Settings[key] = value;
            });
        });
    }

    [Fact]
    public void WithWritesEnabled_AHostSectionWithOnlyWriteRoles_FailsStartup()
    {
        Should.Throw<InvalidOperationException>(() =>
        {
            using SearchHost host = SearchHost.Start(setup =>
            {
                setup.Unconfigure();
                setup.WaitForReadiness = false;
                setup.Settings[$"Federation:Host:WriteRoles:{WriterRole}:0"] = "Patient";
                setup.Settings["Federation:Writes:Enabled"] = "true";
            });
        });
    }

    /// <summary>The switch takes exactly a boolean scalar: <c>true</c> or <c>false</c>, case-insensitive, surrounding spaces ignored.</summary>
    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    public async Task TheSwitch_AcceptsABooleanScalar(string value, bool enabled)
    {
        using SearchHost host = SearchHost.Start(setup =>
        {
            Configure(setup, enabled: false);
            setup.Settings["Federation:Writes:Enabled"] = value;
        });

        (await SendAsync(host, "POST", $"/shards/{East}/Patient", PatientBody, Writer(host), Key)).StatusCode
            .ShouldBe(enabled ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.MethodNotAllowed);
    }

    [Theory]
    [InlineData("Federation:Writes:Enabled", "1")]
    [InlineData("Federation:Writes:Enabled", "on")]
    [InlineData("Federation:Writes:Enabled", "")]
    public void TheSwitch_RefusesAnythingButABooleanScalar_WithOrWithoutAHost(string key, string value)
    {
        foreach (bool withHost in new[] { true, false })
        {
            StartupFailure(
                withHost,
                () =>
                {
                    using SearchHost host = SearchHost.Start(setup =>
                    {
                        if (!withHost)
                        {
                            setup.Unconfigure();
                            setup.WaitForReadiness = false;
                        }

                        setup.Settings[key] = value;
                    });
                },
                $"{key}={value}, host configured: {withHost}");
        }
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

    // A CapabilityStatement is dated by the host that renders it; nothing else in these bodies differs between hosts.
    private static string WithoutDate(string body)
    {
        if (JsonNode.Parse(body) is not JsonObject json)
        {
            return body;
        }

        json.Remove("date");
        return json.ToJsonString();
    }

    private static byte[] Bytes(string before, byte[]? raw = null, string after = "") =>
        [.. Encoding.UTF8.GetBytes(before), .. raw ?? [], .. Encoding.UTF8.GetBytes(after)];

    // A valid Patient of exactly the requested length in bytes.
    private static byte[] PaddedPatient(int length)
    {
        const string Prefix = "{\"resourceType\":\"Patient\",\"text\":{\"div\":\"";
        const string Suffix = "\"}}";
        return Encoding.UTF8.GetBytes(Prefix + new string('x', length - Prefix.Length - Suffix.Length) + Suffix);
    }

    private static IEnumerable<Exception> Chain(Exception failure)
    {
        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            yield return current;
        }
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

    /// <summary>Content that reports no length, so the client sends it chunked without <c>Content-Length</c>.</summary>
    private sealed class UnknownLengthContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    // A host with a read host reports a startup failure through the Federation policy check (OptionsValidationException);
    // a host without one registers no policy, so the write switch fails while the host is built.
    private static Exception StartupFailure(bool readHost, Action start, string? because = null) =>
        readHost
            ? Should.Throw<OptionsValidationException>(start, because)
            : Should.Throw<InvalidOperationException>(start, because);
}
