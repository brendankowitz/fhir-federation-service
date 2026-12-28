using System.Net;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;

namespace Ignixa.Federation.Tests.EvidenceBlob;

/// <summary>
/// A Blob service with no store behind it: the SDK's own pipeline, over a transport that answers every request from the
/// test's script, synchronously and on the calling thread, and records each request it was sent.
/// </summary>
/// <remarks>
/// It needs no container and no network, so it can show what Azurite cannot produce, such as an immutability conflict,
/// or cannot observe, such as whether a response body was read. The client retries nothing, so each request is one the
/// writer made.
/// </remarks>
internal sealed class StubBlobService : IDisposable
{
    private readonly ScriptedHandler _handler;
    private readonly HttpClient _client;
    private readonly HttpClientTransport _transport;

    /// <summary>Initializes a service that answers each request with <paramref name="respond"/>.</summary>
    /// <param name="respond">Answers a request from its method and blob name; it may block, as a transport can.</param>
    public StubBlobService(Func<HttpMethod, string, HttpResponseMessage> respond)
        : this((method, blobName, _) => respond(method, blobName))
    {
    }

    /// <summary>Initializes a service that answers each request with <paramref name="respond"/>, which sees its token.</summary>
    /// <param name="respond">
    /// Answers a request from its method, blob name and the token the pipeline sent it with, which the caller's token
    /// cancels; it may block or throw, as a transport can.
    /// </param>
    public StubBlobService(Func<HttpMethod, string, CancellationToken, HttpResponseMessage> respond)
    {
        _handler = new ScriptedHandler(respond);
        _client = new HttpClient(_handler, disposeHandler: false);
        _transport = new HttpClientTransport(_client);
        var options = new BlobClientOptions { Transport = _transport };
        options.Retry.MaxRetries = 0;
        Container = new BlobContainerClient(new Uri("https://evidence.blob.core.windows.net/evidence"), options);
    }

    /// <summary>A client for the stub's one container: primary only, retrying nothing.</summary>
    public BlobContainerClient Container { get; }

    /// <summary>Every request so far, in order, as its method and blob name: <c>PUT attempts/…</c>.</summary>
    public IReadOnlyList<string> Requests => _handler.Requests;

    /// <summary>A Put Blob's success.</summary>
    public static HttpResponseMessage Created()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Created);
        response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"0x1\"");
        return response;
    }

    /// <summary>A Get Blob that returns <paramref name="bytes"/>.</summary>
    public static HttpResponseMessage Blob(byte[] bytes) => Blob(new MemoryStream(bytes, writable: false), bytes.Length);

    /// <summary>A Get Blob whose headers state <paramref name="length"/> and whose body is <paramref name="body"/>.</summary>
    public static HttpResponseMessage Blob(Stream body, long length)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        response.Content.Headers.ContentLength = length;
        response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"0x1\"");
        response.Headers.Add("x-ms-blob-type", "BlockBlob");
        return response;
    }

    /// <summary>A failure with <paramref name="status"/> and the service error code <paramref name="errorCode"/>.</summary>
    public static HttpResponseMessage Error(HttpStatusCode status, string errorCode)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Add("x-ms-error-code", errorCode);
        return response;
    }

    public void Dispose()
    {
        _transport.Dispose();
        _client.Dispose();
        _handler.Dispose();
    }

    private sealed class ScriptedHandler(Func<HttpMethod, string, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private readonly List<string> _requests = [];

        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // The path is /evidence/<blob name>; the blob name keeps its slashes.
            string blobName = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath)["/evidence/".Length..];
            lock (_requests)
            {
                _requests.Add($"{request.Method} {blobName}");
            }

            return Task.FromResult(respond(request.Method, blobName, cancellationToken));
        }
    }
}
