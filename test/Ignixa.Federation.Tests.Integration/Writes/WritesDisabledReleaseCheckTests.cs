using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.UnitTests.Http;
using Microsoft.Extensions.DependencyInjection;
using Ignixa.Federation.Tests.Integration.Search;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// The vNext A1 "features disabled" release check over the real HTTPS transport: with a distinct write credential
/// configured on every owner, the v1 search, authorization, paging and proxied-read paths never acquire a write
/// identity, and the owners only ever see tokens the federation's own credential provider issued, never the caller's.
/// With writes enabled the same holds, and admitted writes reach no owner.
/// </summary>
/// <remarks>
/// Every <see cref="CatalogBackendRig"/> test is part of this check as well: the rig configures the write credentials and
/// fails its disposal if a write identity was acquired or a caller token reached an owner (see
/// <see cref="CatalogBackendRig.AssertNoWriteIdentityOrForwarding"/>). This class drives the corpus explicitly in both
/// switch positions and asserts the same facts inline, so a failure names the request.
/// </remarks>
public sealed class WritesDisabledReleaseCheckTests
{
    private const string Search = "/Patient?name=Orchid&_count=1";
    private const string SearchTarget = "/fhir/Patient?name=Orchid&_count=1";

    // East holds Patient/p1 in the owners' default script.
    private const string Read = "/shards/k7q2/Patient/p1";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheV1Corpus_NeverAcquiresAWriteIdentity_AndNeverForwardsTheCallerToken(bool writesEnabled)
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => request.Target != SearchTarget
            ? null
            : ScriptedResponse.Json(Searchsets.Page(
                server.BaseUrl + request.Target["/fhir".Length..], null, null, Searchsets.Entry(Searchsets.Patient("dup"))));
        using SearchHost host = await rig.StartAdmittedAsync(writesEnabled: writesEnabled);
        string caller = host.Token();
        string writer = QualifiedWriteTests.Writer(host);

        // Structural: the read transport is built over a registry that holds no write identity at all.
        host.Services.GetRequiredService<ShardRegistry>().Shards.ShouldAllBe(shard => shard.WriteAuth == null);

        // Search, then every next page.
        SearchResult page = await host.GetAsync(Search, caller);
        page.StatusCode.ShouldBe(HttpStatusCode.OK);
        int pages = 1;
        while (page.Link("next") is { } next)
        {
            await WriteAsync(host, writesEnabled, writer);
            page = await host.GetAsync(SearchHost.ToLocal(next), caller);
            page.StatusCode.ShouldBe(HttpStatusCode.OK);
            pages++;
        }

        pages.ShouldBeGreaterThan(1, "the corpus pages");

        // The proxied read, and the authorization refusals of both.
        (await host.GetAsync(Read, caller)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync(Search, token: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await host.GetAsync(Read, token: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await host.GetAsync(Search, writer)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await host.GetAsync(Read, writer)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await WriteAsync(host, writesEnabled, writer);

        rig.Credentials.Requested.ShouldNotBeEmpty("the corpus reached the owners");
        rig.Credentials.Requested.ShouldAllBe(auth => !rig.WriteIdentities.Contains(auth), "reads use only the read identity");
        foreach (RecordedRequest request in rig.Owners.East.Requests.Concat(rig.Owners.West.Requests))
        {
            request.HeaderValues("Authorization").ShouldBe(
                [.. request.HeaderValues("Authorization").Where(v => rig.Credentials.Issued.Contains(v["Bearer ".Length..]))],
                $"{request.Method} {request.Target} carries only a token the federation's provider issued");
            request.HeaderValues("Authorization").ShouldNotContain($"Bearer {caller}");
            request.HeaderValues("Authorization").ShouldNotContain($"Bearer {writer}");
            (request.Method == "GET" || (request.Method == "POST" && request.Target.Contains("/_search", StringComparison.Ordinal)))
                .ShouldBeTrue($"{request.Method} {request.Target} is a read");
        }
    }

    /// <summary>
    /// With writes disabled, stale or invalid write settings on a catalog host change nothing: the view is admitted from the
    /// owners, search pages, and the registry the read transport and the view are built on has the version of the write-free
    /// configuration.
    /// </summary>
    [Fact]
    public async Task WithWritesDisabled_StaleWriteSettings_LeaveAdmissionAndTheRegistryVersionUnchanged()
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => request.Target != SearchTarget
            ? null
            : ScriptedResponse.Json(Searchsets.Page(
                server.BaseUrl + request.Target["/fhir".Length..], null, null, Searchsets.Entry(Searchsets.Patient("dup"))));
        using SearchHost host = await rig.StartAdmittedAsync(configure: setup =>
        {
            setup.Settings["Federation:Shards:0:WriteAuth:Type"] = "Bogus";
            setup.Settings["Federation:Shards:1:WriteAuth:ClientId"] = string.Empty;
            setup.Settings[$"Federation:Host:WriteRoles:{SearchWorld.ReaderRole}:0"] = "Patient";
        });

        (await host.GetAsync(Search, host.Token())).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync(Read, host.Token())).StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Services.GetRequiredService<ShardRegistry>().Version.ShouldBe(rig.Registry.Version);
    }

    /// <summary>
    /// A switch that is a section rather than a boolean scalar is refused at startup, not read as off. Only a file-based
    /// configuration can express it (the test host's setting channel also passes every parent path with an empty value), so
    /// this uses the rig, whose host reads its <c>Federation</c> settings from <c>appsettings.json</c>.
    /// </summary>
    [Theory]
    [InlineData("Federation:Writes:Enabled:0")]
    [InlineData("Federation:Writes:Enabled:Value")]
    public async Task ASwitchWithChildren_FailsStartup(string key)
    {
        await using var rig = new CatalogBackendRig();

        InvalidOperationException failure = Should.Throw<InvalidOperationException>(() =>
        {
            using SearchHost host = rig.Start(setup => setup.Settings[key] = "true");
        });

        failure.Message.ShouldContain("Federation:Writes:Enabled");
    }

    /// <summary>Sends one admitted write of each kind; enabled, each is refused before dispatch, disabled each is the v1 405.</summary>
    private static async Task WriteAsync(SearchHost host, bool writesEnabled, string writer)
    {
        foreach ((string method, string path, string? body) in new[]
        {
            ("POST", "/shards/k7q2/Patient", """{"resourceType":"Patient"}"""),
            ("PUT", "/shards/k7q2/Patient/dup", """{"resourceType":"Patient","id":"dup"}"""),
            ("DELETE", "/shards/k7q2/Patient/dup", (string?)null),
        })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.TryAddWithoutValidation("Idempotency-Key", "\"release-check\"");
            if (body is not null)
            {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/fhir+json");
            }

            SearchResult result = await host.SendAsync(request, writer);
            result.StatusCode.ShouldBe(writesEnabled ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.MethodNotAllowed, $"{method} {path}");
        }
    }
}
