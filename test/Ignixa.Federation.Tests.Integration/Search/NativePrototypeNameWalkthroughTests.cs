using System.Net;
using System.Text.Json;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Search.NativePrototypeHost;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The developer-guide walkthrough <c>Patient?name=Orchid&amp;_count=1</c>, run by the stock catalog <c>Program</c> over two
/// real native shards: east is a stock Ignixa server and west a stock Microsoft FHIR Server, both started by
/// <c>deploy/prototype/shards/start.py</c>, composed by <see cref="NativePrototypeHost"/>. The test is opt-in: it is skipped
/// unless <c>FED_NATIVE_EAST_BASE</c> and <c>FED_NATIVE_WEST_BASE</c> are set, so no native behaviour is claimed. When
/// <c>FED_NATIVE_RECEIPTS</c> names a directory, the gateway requests and responses and the direct owner reads are written there.
/// </summary>
public sealed class NativePrototypeNameWalkthroughTests
{
    private const int MaxPages = 5;

    [Fact]
    public async Task NameSearch_MergesTheSameIdFromTwoNativeOwners_AndFamilyIsStillRefused()
    {
        (string eastBase, string westBase) = RequireBases();
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string? receipts = Receipts();
        using var contentRoot = new ContentRoot(receipts);
        using SearchHost host = Start(contentRoot.Path, eastBase, westBase);

        // 1. Admitted: the catalog backend reads the owners' capability statements and goes ready.
        await host.WaitForReadinessAsync();
        SearchResult ready = await host.GetAsync("/health/ready", token: null);
        ready.StatusCode.ShouldBe(HttpStatusCode.OK);
        await WriteAsync(receipts, "ready.txt", $"GET /health/ready\n{(int)ready.StatusCode}\n{ready.Body}", cancellationToken);

        // 2. The first page has one entry and a next link.
        const string Search = "/Patient?name=Orchid&_count=1";
        SearchResult page = await host.GetAsync(Search, host.Token());
        await WriteAsync(receipts, "gateway-page1.json", Receipt(Search, page), cancellationToken);
        page.StatusCode.ShouldBe(HttpStatusCode.OK);
        page.Entries.Count.ShouldBe(1);
        page.Link("next").ShouldNotBeNull();

        // 3. Following next gives the other owner's entry, and nothing follows it. The raw Bundle bodies are kept: the
        // witness below reads search.mode, which SearchResult.Entries drops.
        var bodies = new List<string> { page.Body };
        int pages = 1;
        while (page.Link("next") is { } next)
        {
            pages++;
            pages.ShouldBeLessThanOrEqualTo(MaxPages);
            page = await host.FollowAsync(next);
            await WriteAsync(receipts, $"gateway-page{pages}.json", Receipt(SearchHost.ToLocal(next), page), cancellationToken);
            page.StatusCode.ShouldBe(HttpStatusCode.OK);
            if (pages == 2)
            {
                page.Entries.Count.ShouldBe(1);
            }

            bodies.Add(page.Body);
        }

        // 4. Exactly the two raw matches, canonical unversioned owner URLs, before anything is read from an owner.
        NameWalkthroughWitness.AssertExactlyTheTwoDups(bodies, eastBase, westBase);

        // 5. Each of those exact URLs reads the same resource straight from its owner.
        // No redirects: a 302 must fail the 200 assertion rather than be followed and recorded as the owner's answer.
        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        using var direct = new HttpClient(handler, disposeHandler: false);
        await ReadDirectAsync(direct, NameWalkthroughWitness.DupUrl(eastBase), "Eli", receipts, "direct-east.json", cancellationToken);
        await ReadDirectAsync(direct, NameWalkthroughWitness.DupUrl(westBase), "Gus", receipts, "direct-west.json", cancellationToken);

        // 6. The stock catalog admits name, and only name.
        const string Family = "/Patient?family=Orchid";
        SearchResult refused = await host.GetAsync(Family, host.Token());
        await WriteAsync(receipts, "gateway-family.json", Receipt(Family, refused), cancellationToken);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static async Task ReadDirectAsync(
        HttpClient direct,
        string url,
        string given,
        string? receipts,
        string file,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/fhir+json");
        using HttpResponseMessage response = await direct.SendAsync(request, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        await WriteAsync(receipts, file, $"GET {url}\n{(int)response.StatusCode}\n{body}", cancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using JsonDocument document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("resourceType").GetString().ShouldBe("Patient");
        document.RootElement.GetProperty("id").GetString().ShouldBe("dup");
        NameWalkthroughWitness.FamilyName(document.RootElement).ShouldBe("Orchid");
        NameWalkthroughWitness.GivenName(document.RootElement).ShouldBe(given);
    }
}

/// <summary>
/// What counts as a successful <c>Patient?name=Orchid&amp;_count=1</c> run (docs/guides/client-developer-guide.md, "What counts
/// as success"), read from the raw gateway Bundle pages. <c>SearchResult.Entries</c> drops <c>search.mode</c>, so a pair of
/// <c>include</c> entries would pass a check built on it; this reads the Bundle JSON itself.
/// </summary>
internal static class NameWalkthroughWitness
{
    /// <summary>Gets the one canonical, unversioned URL of <c>Patient/dup</c> at an owner.</summary>
    public static string DupUrl(string ownerBase) => ownerBase.TrimEnd('/') + "/Patient/dup";

    /// <summary>Reads every entry of every page, in order, whatever its mode or resource.</summary>
    public static IReadOnlyList<Entry> Read(IEnumerable<string> rawPageBodies)
    {
        var entries = new List<Entry>();
        foreach (string body in rawPageBodies)
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("entry", out JsonElement page))
            {
                continue;
            }

            foreach (JsonElement entry in page.EnumerateArray())
            {
                string mode = entry.TryGetProperty("search", out JsonElement search) && search.TryGetProperty("mode", out JsonElement m)
                    ? m.GetString() ?? string.Empty
                    : string.Empty;
                string fullUrl = entry.TryGetProperty("fullUrl", out JsonElement url) ? url.GetString() ?? string.Empty : string.Empty;
                if (entry.TryGetProperty("resource", out JsonElement resource))
                {
                    entries.Add(new Entry(
                        mode,
                        fullUrl,
                        resource.TryGetProperty("resourceType", out JsonElement type) ? type.GetString() ?? string.Empty : string.Empty,
                        resource.TryGetProperty("id", out JsonElement id) ? id.GetString() ?? string.Empty : string.Empty,
                        GivenName(resource),
                        FamilyName(resource)));
                }
                else
                {
                    entries.Add(new Entry(mode, fullUrl, string.Empty, string.Empty, string.Empty, string.Empty));
                }
            }
        }

        return entries;
    }

    /// <summary>
    /// Requires exactly two entries across all pages, both raw <c>match</c> entries of <c>Patient/dup</c>, whose full URLs,
    /// family and given names are exactly the east canonical URL with Orchid Eli and the west canonical URL with Orchid Gus.
    /// Full URLs compare as strings, so a version, query string, trailing slash, other id or other host fails, as does any
    /// extra entry of any mode. The family must be exactly Orchid: a same-id patient named otherwise does not match
    /// <c>name=Orchid</c>.
    /// </summary>
    public static void AssertExactlyTheTwoDups(IEnumerable<string> rawPageBodies, string eastBase, string westBase)
    {
        IReadOnlyList<Entry> entries = Read(rawPageBodies);
        entries.Count.ShouldBe(2, "Exactly two entries must appear across all pages.");
        entries.Select(e => e.Mode).ShouldAllBe(mode => mode == "match", "Every entry must be a raw match.");
        entries.ShouldAllBe(e => e.ResourceType == "Patient" && e.Id == "dup", "Both matches must be Patient/dup.");
        (string FullUrl, string Family, string Given)[] expected =
            [(DupUrl(eastBase), "Orchid", "Eli"), (DupUrl(westBase), "Orchid", "Gus")];
        entries.Select(e => (e.FullUrl, e.Family, e.Given)).OrderBy(t => t.FullUrl, StringComparer.Ordinal).ShouldBe(
            expected.OrderBy(t => t.FullUrl, StringComparer.Ordinal),
            "The matches must be exactly the canonical east and west URLs, each with family Orchid and its own given name.");
    }

    /// <summary>Gets the Patient's family names, comma-joined: one name for the fixture's single-name patients.</summary>
    public static string FamilyName(JsonElement patient) =>
        patient.TryGetProperty("name", out JsonElement names) && names.ValueKind == JsonValueKind.Array
            ? string.Join(
                ",",
                names.EnumerateArray()
                    .Where(n => n.TryGetProperty("family", out _))
                    .Select(n => n.GetProperty("family").GetString() ?? string.Empty))
            : string.Empty;

    /// <summary>Gets the Patient's given names, comma-joined: one name for the fixture's single-given patients.</summary>
    public static string GivenName(JsonElement patient) =>
        patient.TryGetProperty("name", out JsonElement names) && names.ValueKind == JsonValueKind.Array
            ? string.Join(
                ",",
                names.EnumerateArray()
                    .Where(n => n.TryGetProperty("given", out _))
                    .SelectMany(n => n.GetProperty("given").EnumerateArray().Select(g => g.GetString() ?? string.Empty)))
            : string.Empty;

    /// <summary>One Bundle entry as the witness sees it.</summary>
    internal readonly record struct Entry(string Mode, string FullUrl, string ResourceType, string Id, string Given, string Family);
}
