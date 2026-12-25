using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Search;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// A caller who may not write learns nothing about shards or the request from the denial. Across every way a write can
/// also be wrong (unknown alias, a shard without a write credential, an invalid id, body, media type or size, a missing
/// or invalid <c>Idempotency-Key</c>, a conditional header or query), an unauthenticated caller always gets the same
/// <c>401</c> and a caller without a write grant for the type always gets the same <c>403</c> as for a valid write to a
/// valid shard: same status, same <c>OperationOutcome</c> body and same headers, so no <c>Allow</c> reveals a shard's
/// capability. A denied request makes no backend call at all, not even a read or probe, and acquires no credential of any
/// identity, read or write.
/// </summary>
/// <remarks>
/// <para>
/// Runs on the catalog host over the real HTTPS transport, the one host whose credential provider records every identity
/// requested and whose owners record every request. Shard <c>p5w8</c> (west) has no write credential, so a writer gets
/// <c>405</c> there.
/// </para>
/// <para>
/// Zero calls is measured, not inferred: once admitted the host makes no owner call on its own (the capability refresher
/// sweeps every ten minutes and the publication worker's currency check is in memory). The test proves that quiet across
/// an idle window longer than two worker cadences before it relies on it, so background traffic fails the test loudly
/// rather than being excused.
/// </para>
/// </remarks>
public sealed class WriteDenialMatrixTests
{
    private const string East = "k7q2";
    private const string NoWriteCredential = "p5w8";
    private const string Key = "\"denial-matrix\"";

    public static TheoryData<string> DeniedCallers => ["anonymous", "reader without a write role", "writer without a grant for the type"];

    [Theory]
    [MemberData(nameof(DeniedCallers))]
    public async Task EveryWayAWriteCanAlsoBeWrong_GetsTheDenialOfAValidWrite(string caller)
    {
        await using var rig = new CatalogBackendRig();
        using SearchHost host = await rig.StartAdmittedAsync(writesEnabled: true, configure: setup =>
        {
            foreach (string key in setup.Settings.Keys.Where(k => k.StartsWith("Federation:Shards:1:WriteAuth:", StringComparison.Ordinal)).ToArray())
            {
                setup.Settings.Remove(key);
            }
        });
        (string? token, string type, HttpStatusCode denial) = caller switch
        {
            "anonymous" => ((string?)null, "Patient", HttpStatusCode.Unauthorized),
            "reader without a write role" => (host.Token(), "Patient", HttpStatusCode.Forbidden),
            _ => (QualifiedWriteTests.Writer(host), "Observation", HttpStatusCode.Forbidden),
        };

        // The control first: a writer may write Patient on east, and an admitted write is refused only for want of a ledger.
        Answer admitted = await SendAsync(host, Valid("POST", $"/shards/{East}/Patient", """{"resourceType":"Patient"}"""), QualifiedWriteTests.Writer(host));
        admitted.Status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        Answer noCredential = await SendAsync(host, Valid("POST", $"/shards/{NoWriteCredential}/Patient", """{"resourceType":"Patient"}"""), QualifiedWriteTests.Writer(host));
        noCredential.Status.ShouldBe(HttpStatusCode.MethodNotAllowed, "a writer does learn which owner takes no writes");

        Traffic quiet = Traffic.Of(rig);
        await Task.Delay(TimeSpan.FromSeconds(2.5), TestContext.Current.CancellationToken);
        Traffic.Of(rig).ShouldBe(quiet, "the admitted host is quiet on its own, so every delta below belongs to one request");

        Traffic before = Traffic.Of(rig);
        Answer expected = await SendAsync(host, Valid("POST", $"/shards/{East}/{type}", $$"""{"resourceType":"{{type}}"}"""), token);
        expected.Status.ShouldBe(denial);
        expected.Headers.Keys.ShouldNotContain("Allow");
        Traffic.Of(rig).ShouldBe(before, $"{caller}: the denial of a valid write makes no backend call and acquires no credential");

        foreach ((string name, Func<HttpRequestMessage> request) in Variants(type))
        {
            before = Traffic.Of(rig);
            Answer actual = await SendAsync(host, request(), token);

            actual.Status.ShouldBe(expected.Status, $"{caller}: {name}");
            actual.Body.ShouldBe(expected.Body, $"{caller}: {name}");
            actual.Headers.ShouldBe(expected.Headers, $"{caller}: {name}");
            Traffic.Of(rig).ShouldBe(before, $"{caller}: {name} makes no backend call and acquires no credential");
        }

        rig.Credentials.Requested.ShouldAllBe(auth => !rig.WriteIdentities.Contains(auth), "no write identity is acquired");
        foreach (RecordedRequest request in rig.Owners.East.Requests.Concat(rig.Owners.West.Requests))
        {
            (request.Method == "GET" || (request.Method == "POST" && request.Target.Contains("/_search", StringComparison.Ordinal)))
                .ShouldBeTrue($"{request.Method} {request.Target} is a read, not a write");
        }
    }

    private static IEnumerable<(string Name, Func<HttpRequestMessage> Request)> Variants(string type)
    {
        string body = $$"""{"resourceType":"{{type}}"}""";
        string put = $$"""{"resourceType":"{{type}}","id":"dup"}""";
        byte[] oversized = Encoding.UTF8.GetBytes(
            "{\"resourceType\":\"" + type + "\",\"text\":{\"div\":\"" + new string('x', Api.Writes.QualifiedWrites.MaxBodyBytes) + "\"}}");

        yield return ("a valid PUT", () => Valid("PUT", $"/shards/{East}/{type}/dup", put));
        yield return ("a valid DELETE", () => Valid("DELETE", $"/shards/{East}/{type}/dup", null));
        yield return ("an unknown alias", () => Valid("POST", $"/shards/zz99/{type}", body));
        yield return ("an alias that does not parse", () => Valid("POST", $"/shards/not_an_alias/{type}", body));
        yield return ("an unknown alias on PUT", () => Valid("PUT", $"/shards/zz99/{type}/dup", put));
        yield return ("a shard without a write credential", () => Valid("POST", $"/shards/{NoWriteCredential}/{type}", body));
        yield return ("a shard without a write credential on DELETE", () => Valid("DELETE", $"/shards/{NoWriteCredential}/{type}/dup", null));
        yield return ("an invalid id", () => Valid("PUT", $"/shards/{East}/{type}/a..b!", put));
        // An id of "." or ".." cannot be sent: System.Uri removes dot segments, percent-encoded or not, as Kestrel does, so
        // the host receives another path. Admission still refuses them, for a transport that does not normalize.
        yield return ("JSON that does not parse", () => Valid("POST", $"/shards/{East}/{type}", """{"resourceType":"""));
        yield return ("another resource type", () => Valid("POST", $"/shards/{East}/{type}", """{"resourceType":"Basic"}"""));
        yield return ("a PUT whose body id differs", () => Valid("PUT", $"/shards/{East}/{type}/dup", $$"""{"resourceType":"{{type}}","id":"other"}"""));
        yield return ("no body", () => WithKey(new HttpRequestMessage(HttpMethod.Post, $"/shards/{East}/{type}")));
        yield return ("invalid UTF-8", () => Raw("POST", $"/shards/{East}/{type}", [.. Encoding.UTF8.GetBytes(body[..^1]), 0xFF, (byte)'}'], "application/fhir+json", chunked: false));
        yield return ("application/json", () => Raw("POST", $"/shards/{East}/{type}", Encoding.UTF8.GetBytes(body), "application/json", chunked: false));
        yield return ("a non-UTF-8 charset", () => Raw("POST", $"/shards/{East}/{type}", Encoding.UTF8.GetBytes(body), "application/fhir+json; charset=latin1", chunked: false));
        yield return ("an oversized body with a declared length", () => Raw("POST", $"/shards/{East}/{type}", oversized, "application/fhir+json", chunked: false));
        yield return ("an oversized body of unknown length", () => Raw("POST", $"/shards/{East}/{type}", oversized, "application/fhir+json", chunked: true));
        yield return ("an oversized body to an unknown alias", () => Raw("POST", $"/shards/zz99/{type}", oversized, "application/fhir+json", chunked: true));
        yield return ("no Idempotency-Key", () => Without(Valid("POST", $"/shards/{East}/{type}", body)));
        yield return ("an invalid Idempotency-Key", () => Replace(Valid("POST", $"/shards/{East}/{type}", body), "Idempotency-Key", "k1"));
        yield return ("a repeated Idempotency-Key", () => Add(Valid("POST", $"/shards/{East}/{type}", body), "Idempotency-Key", "\"other\""));
        yield return ("If-Match", () => Add(Valid("PUT", $"/shards/{East}/{type}/dup", put), "If-Match", "W/\"1\""));
        yield return ("If-None-Exist", () => Add(Valid("POST", $"/shards/{East}/{type}", body), "If-None-Exist", "identifier=x"));
        yield return ("If-Unmodified-Since on DELETE", () => Add(Valid("DELETE", $"/shards/{East}/{type}/dup", null), "If-Unmodified-Since", "Tue, 15 Dec 2026 00:00:00 GMT"));
        yield return ("a query string", () => Valid("POST", $"/shards/{East}/{type}?_format=json", body));
        yield return ("every problem at once", () => Add(
            Without(Raw("PUT", $"/shards/{NoWriteCredential}/{type}/a..b!", oversized, "application/json", chunked: true)), "If-Match", "*"));
    }

    private static HttpRequestMessage Valid(string method, string path, string? body) =>
        body is null
            ? WithKey(new HttpRequestMessage(new HttpMethod(method), path))
            : Raw(method, path, Encoding.UTF8.GetBytes(body), "application/fhir+json", chunked: false);

    private static HttpRequestMessage Raw(string method, string path, byte[] body, string contentType, bool chunked)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = chunked ? new UnknownLengthContent(body) : new ByteArrayContent(body),
        };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType).ShouldBeTrue();
        return WithKey(request);
    }

    private static HttpRequestMessage WithKey(HttpRequestMessage request) => Add(request, "Idempotency-Key", Key);

    private static HttpRequestMessage Add(HttpRequestMessage request, string name, string value)
    {
        request.Headers.TryAddWithoutValidation(name, value).ShouldBeTrue();
        return request;
    }

    private static HttpRequestMessage Replace(HttpRequestMessage request, string name, string value)
    {
        request.Headers.Remove(name);
        return Add(request, name, value);
    }

    private static HttpRequestMessage Without(HttpRequestMessage request)
    {
        request.Headers.Remove("Idempotency-Key");
        return request;
    }

    private static async Task<Answer> SendAsync(SearchHost host, HttpRequestMessage request, string? token)
    {
        using (request)
        {
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using HttpResponseMessage response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
            string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            // Every response and content header, in a stable order; nothing is excluded.
            var headers = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers.Concat(response.Content.Headers))
            {
                headers[header.Key] = string.Join(", ", header.Value);
            }

            return new Answer(response.StatusCode, body, headers);
        }
    }

    private sealed record Answer(HttpStatusCode Status, string Body, SortedDictionary<string, string> Headers);

    /// <summary>Every request each owner has received, and every credential acquisition of any identity.</summary>
    private sealed record Traffic(int EastRequests, int WestRequests, int CredentialAcquisitions)
    {
        public static Traffic Of(CatalogBackendRig rig) =>
            new(rig.Owners.East.Requests.Count, rig.Owners.West.Requests.Count, rig.Credentials.Calls);
    }

    /// <summary>Content that reports no length, so the client sends it chunked without <c>Content-Length</c>.</summary>
    private sealed class UnknownLengthContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
