using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Ignixa.Federation.Tests.Integration.Authentication;
using Ignixa.Federation.Tests.Integration.Search;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// Caller admission for qualified writes (design spec §10.4): a write spends one token and holds one principal and one
/// replica permit from the bucket searches and reads share, keyed as a read is; it is admitted after authentication and
/// the write grant and before its body is read, and its permit comes back however the write ends.
/// </summary>
public sealed class WriteAdmissionTests
{
    private const string Key = "\"admission-key\"";
    private const string Patient = """{"resourceType":"Patient"}""";

    [Fact]
    public async Task AWriteAndAReadShareOneBucket()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string caller = ReaderAndWriter(host);

        (await WriteAsync(host, caller, Patient)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, "admitted; refused for want of a ledger");

        (await host.GetAsync("/Patient?name=Orchid", caller)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task AReadSpendsTheTokenAWriteNeeds_AndTheThrottledWriteNeverExaminesItsBody()
    {
        using SearchHost host = Start(requestsPerMinute: 1, burst: 1);
        string caller = ReaderAndWriter(host);
        (await host.GetAsync("/Patient?name=Orchid", caller)).StatusCode.ShouldBe(HttpStatusCode.OK);
        int calls = host.Shards.Calls.Count;

        // Admitted, either body would be refused (400 and 413); throttled, neither is looked at.
        SearchResult invalid = await WriteAsync(host, caller, "not json");
        SearchResult oversized = await WriteAsync(host, caller, new string('x', Api.Writes.QualifiedWrites.MaxBodyBytes + 1));

        invalid.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        oversized.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        invalid.RetryAfter.ShouldNotBeNull();
        host.Shards.Calls.Count.ShouldBe(calls);
    }

    [Fact]
    public async Task TheWritePermitComesBack_After503_400_413_AndAClientAbort()
    {
        using SearchHost host = Start(concurrency: 1);
        string caller = ReaderAndWriter(host);

        // Each write's permit is released when the server finishes its response, slightly after the client has the answer,
        // so every next step waits for the server's own count to return to zero rather than racing it.
        (await WriteAsync(host, caller, Patient)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        await host.WaitForPermitsAsync(0);
        (await WriteAsync(host, caller, "not json")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await host.WaitForPermitsAsync(0);
        (await WriteAsync(host, caller, new string('x', Api.Writes.QualifiedWrites.MaxBodyBytes + 1))).StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        await host.WaitForPermitsAsync(0);

        // A body that never finishes holds the only slot until its client gives up. The server's count proves the write
        // was admitted before anything else is sent, so no other request can take the slot first.
        using var stalled = new StalledContent();
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
#pragma warning disable CA2025 // The send is awaited below, inside the scope of both disposables.
        Task<SearchResult> hung = SendAsync(host, caller, stalled, abort.Token);
#pragma warning restore CA2025
        await host.WaitForPermitsAsync(1);
        (await host.GetAsync("/Patient?name=Orchid", caller)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        hung.IsCompleted.ShouldBeFalse("the stalled write still holds the slot");

        await abort.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(hung);
        await host.WaitForPermitsAsync(0);
        (await host.GetAsync("/Patient?name=Orchid", caller)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static SearchHost Start(int concurrency = 100, int requestsPerMinute = 6000, int burst = 1000) =>
        SearchHost.Start(setup =>
        {
            QualifiedWriteTests.Configure(setup);
            setup.Settings["Federation:Limits:Callers:MaxConcurrentRequests"] = $"{concurrency}";
            setup.Settings["Federation:Limits:Callers:RequestsPerMinute"] = $"{requestsPerMinute}";
            setup.Settings["Federation:Limits:Callers:Burst"] = $"{burst}";
        });

    // One identity with both grants, so its reads and writes share one admission key.
    private static string ReaderAndWriter(SearchHost host) =>
        host.Token(new SyntheticTokenRequest { Roles = [SearchWorld.ReaderRole, QualifiedWriteTests.WriterRole], ObjectId = "oid-writer" });

    private static Task<SearchResult> WriteAsync(SearchHost host, string token, string body)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/fhir+json");
        return SendAsync(host, token, content, TestContext.Current.CancellationToken);
    }

    private static async Task<SearchResult> SendAsync(SearchHost host, string token, HttpContent content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/shards/k7q2/Patient") { Content = content };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Key);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await host.Client.SendAsync(request, cancellationToken);
        return await SearchResult.ReadAsync(response);
    }

    // Sends the start of a JSON body with no length, then waits until the request is cancelled.
    private sealed class StalledContent : HttpContent
    {
        public StalledContent() => Headers.ContentType = MediaTypeHeaderValue.Parse("application/fhir+json");

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync("{\"resourceType\":"u8.ToArray(), cancellationToken);
            await stream.FlushAsync(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
