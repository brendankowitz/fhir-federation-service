using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.ContainerOracle;

/// <summary>
/// The harness's own HTTPS client for the shard and oracle containers: it trusts only the run's certificate, never
/// follows redirects, sends no credentials and bounds every exchange. Used to seed, verify and search the containers
/// directly; the gateway has its own transport.
/// </summary>
internal sealed class ShardHttp : IDisposable
{
    private const int MaxPages = 50;

    private readonly HttpClient _http;

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The client owns and disposes its handler.")]
    public ShardHttp(X509Certificate2 trust)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
        };
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            CustomTrustStore = { trust },
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
    }

    public async Task<(HttpStatusCode Status, JsonNode? Body)> GetAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/fhir+json"));
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
        return (response.StatusCode, await ReadAsync(response, cancellationToken));
    }

    /// <summary>Writes a resource under its own id.</summary>
    /// <exception cref="InvalidOperationException">The server did not accept the write.</exception>
    public async Task PutAsync(string baseUrl, JsonObject resource, CancellationToken cancellationToken)
    {
        string target = $"{baseUrl.TrimEnd('/')}/{resource["resourceType"]}/{resource["id"]}";
        using var request = new HttpRequestMessage(HttpMethod.Put, target)
        {
            Content = new StringContent(resource.ToJsonString(), Encoding.UTF8, "application/fhir+json"),
        };
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
        {
            throw new InvalidOperationException($"PUT {resource["resourceType"]}/{resource["id"]} answered HTTP {(int)response.StatusCode}.");
        }
    }

    /// <summary>
    /// Runs a search and follows every <c>next</c> link, requiring each page to be a 200 searchset Bundle whose <c>next</c>,
    /// if any, is well formed and on <paramref name="baseUrl"/> (<see cref="NativeSearchsets.NextLink"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">A page failed, or the search did not end within the page bound.</exception>
    /// <exception cref="InvalidDataException">A page's <c>next</c> link is malformed.</exception>
    public async Task<IReadOnlyList<JsonNode>> SearchAllAsync(string baseUrl, string query, CancellationToken cancellationToken)
    {
        var pages = new List<JsonNode>();
        string? url = $"{baseUrl.TrimEnd('/')}/{query}";
        while (url is not null)
        {
            if (pages.Count == MaxPages)
            {
                throw new InvalidOperationException($"{query} did not end within {MaxPages} pages.");
            }

            (HttpStatusCode status, JsonNode? body) = await GetAsync(url, cancellationToken);
            if (status != HttpStatusCode.OK || body is null)
            {
                throw new InvalidOperationException($"{query} answered HTTP {(int)status} on page {pages.Count + 1}.");
            }

            if ((string?)body["resourceType"] != "Bundle" || (string?)body["type"] != "searchset")
            {
                throw new InvalidOperationException($"{query} answered a 200 that is not a searchset Bundle on page {pages.Count + 1}.");
            }

            pages.Add(body);
            url = NativeSearchsets.NextLink(body, baseUrl, $"{query} page {pages.Count}");
        }

        return pages;
    }

    /// <summary>The gateway page's <c>next</c> link; native shard pages use <see cref="NativeSearchsets.NextLink"/>.</summary>
    public static string? NextLink(JsonNode page) =>
        (page["link"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(link => string.Equals((string?)link["relation"], "next", StringComparison.OrdinalIgnoreCase))
            .Select(link => (string?)link["url"])
            .FirstOrDefault();

    public void Dispose() => _http.Dispose();

    private static async Task<JsonNode?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return text.Length == 0 ? null : JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
