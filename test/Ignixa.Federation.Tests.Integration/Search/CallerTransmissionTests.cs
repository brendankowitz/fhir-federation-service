using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Continuations;
using Ignixa.Federation.Tests.Integration.Reads;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The transmission bound (design spec §10.4) on a real Kestrel socket: once a response that holds a caller's admission
/// permit starts, the client has one more request-timeout period to take it, or the connection is aborted and the permit
/// comes back. A reader that keeps up within that period gets the whole response.
/// </summary>
public sealed class CallerTransmissionTests
{
    private const string Read = "/shards/k7q2/Patient/dup";

    // 60 days is longer than one platform timer wait (about 49.7 days), so the deadline must be rearmed, not refused.
    [Theory]
    [InlineData("00:00:30")]
    [InlineData("60.00:00:00")]
    public async Task AStalledReader_LosesItsConnectionAfterOneMoreRequestTimeout_AndItsSlotComesBack(string requestTimeout)
    {
        var clock = new SettableClock(DateTimeOffset.UtcNow) { FreezeTimestamps = true };
        TimeSpan bound = TimeSpan.Parse(requestTimeout, System.Globalization.CultureInfo.InvariantCulture);
        using SearchHost host = Start(LargeResource(32 * 1024 * 1024), clock, requestTimeout);
        string caller = host.Token();

        using TcpClient stalled = await SendRawAsync(host, caller);

        // Read only the status line and headers: the response has started, it was admitted, and its body is then never read.
        (await ReadHeadAsync(stalled.GetStream())).ShouldStartWith("HTTP/1.1 200 OK");

        // The stalled response holds the caller's only slot.
        await WaitUntilAsync(async () => (await host.GetAsync(Read, caller)).StatusCode == HttpStatusCode.TooManyRequests);

        // Just short of the bound nothing changes; at the bound the connection is aborted and the slot is released. A long
        // jump can age the signing metadata past its freshness bound, and its refresh is asynchronous, so wait for
        // readiness before each check rather than reading a 503 as a released slot.
        clock.Now = clock.Now.Add(bound - TimeSpan.FromSeconds(1));
        await host.WaitForReadinessAsync();
        (await host.GetAsync(Read, caller)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        clock.Now = clock.Now.AddSeconds(1);
        await host.WaitForReadinessAsync();
        await WaitUntilAsync(async () => (await host.GetAsync(Read, caller)).StatusCode == HttpStatusCode.OK);
    }

    [Fact]
    public async Task ASlowButSteadyReader_WithinTheBound_GetsTheWholeResponse()
    {
        const int size = 2 * 1024 * 1024;
        using SearchHost host = Start(LargeResource(size), clock: null, requestTimeout: "00:00:20");
        string caller = host.Token();

        using TcpClient client = await SendRawAsync(host, caller);
        NetworkStream stream = client.GetStream();
        var received = new MemoryStream();
        var buffer = new byte[32 * 1024];
        var timer = Stopwatch.StartNew();
        int read;
        while ((read = await stream.ReadAsync(buffer, TestContext.Current.CancellationToken)) > 0)
        {
            await received.WriteAsync(buffer.AsMemory(0, read), TestContext.Current.CancellationToken);
            if (EndsResponse(received, size))
            {
                break;
            }

            // Paced by the bytes actually read, whatever each read returns: 512 KiB a second takes about 4 seconds for the
            // whole body, far inside the 20-second bound.
            TimeSpan due = TimeSpan.FromSeconds(received.Length / (512.0 * 1024));
            if (due > timer.Elapsed)
            {
                await Task.Delay(due - timer.Elapsed, TestContext.Current.CancellationToken);
            }
        }

        EndsResponse(received, size).ShouldBeTrue($"{received.Length} bytes after {timer.Elapsed}");
        Encoding.ASCII.GetString(received.GetBuffer(), 0, 15).ShouldBe("HTTP/1.1 200 OK");
    }

    // Over HTTP/2 the deadline aborts the stalled stream, not the connection: a sibling stream opened before the abort,
    // part-read and held open across it, is finished afterwards, a new stream is served, and only one connection is ever
    // used (issue #90).
    [Fact]
    public async Task OverHttp2_AbortingAStalledStream_LeavesItsSiblingStreamsWorking()
    {
        const int size = 8 * 1024 * 1024;
        var clock = new SettableClock(DateTimeOffset.UtcNow) { FreezeTimestamps = true };
        using SearchHost host = Start(LargeResource(size), clock, "00:00:30", concurrency: 2, http2Only: true);
        HttpClient http2 = host.Client;
        http2.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", host.Token());

        // The stalled stream: its headers arrive, then its body is never read, so flow control blocks the server.
        using HttpResponseMessage stalled = await OpenAsync(http2);

        // The sibling opens 20 s into the stalled stream's 30 s bound, so the abort at 30 s is not its own deadline. Part of
        // its body is read, then it is held open across the abort.
        clock.Now = clock.Now.AddSeconds(20);
        using HttpResponseMessage sibling = await OpenAsync(http2);
        await using Stream siblingBody = await sibling.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        var head = new byte[64 * 1024];
        await siblingBody.ReadExactlyAsync(head, TestContext.Current.CancellationToken);

        clock.Now = clock.Now.AddSeconds(10);
        using (var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            guard.CancelAfter(TimeSpan.FromSeconds(30));
            Exception? reset = null;
            try
            {
                await using Stream body = await stalled.Content.ReadAsStreamAsync(guard.Token);
                await body.CopyToAsync(Stream.Null, guard.Token);
            }
            catch (IOException ex)
            {
                reset = ex;
            }

            reset.ShouldNotBeNull("the stalled stream should be reset, not completed").ShouldBeAssignableTo<HttpIOException>();
        }

        // The sibling, held across the abort, finishes whole; then a new stream is served, all on the one connection.
        long rest = 0;
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await siblingBody.ReadAsync(buffer, TestContext.Current.CancellationToken)) > 0)
        {
            rest += read;
        }

        (head.Length + rest).ShouldBe(size);
        await DrainAsync(http2);
        host.Connections.ShouldBe(1);
    }

    private static async Task<HttpResponseMessage> OpenAsync(HttpClient http2)
    {
        HttpResponseMessage response = await http2.GetAsync(new Uri(Read, UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Version.ShouldBe(HttpVersion.Version20);
        return response;
    }

    private static async Task DrainAsync(HttpClient http2)
    {
        using HttpResponseMessage response = await http2.GetAsync(new Uri(Read, UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Version.ShouldBe(HttpVersion.Version20);
        byte[] body = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        body.Length.ShouldBe(8 * 1024 * 1024);
    }

    private static SearchHost Start(byte[] resource, SettableClock? clock, string requestTimeout, int concurrency = 1, bool http2Only = false) =>
        SearchHost.Start(setup =>
        {
            setup.UseKestrel = true;
            setup.Http2Only = http2Only;
            setup.Time = clock;
            setup.Settings["Federation:Timeouts:Request"] = requestTimeout;
            setup.Settings["Federation:Timeouts:BackendCall"] = "00:00:05";
            setup.Settings["Federation:Timeouts:ChainSubquery"] = "00:00:05";
            setup.Settings["Federation:Limits:Callers:MaxConcurrentRequests"] = $"{concurrency}";
            var binding = new ScriptedReadBinding
            {
                Script = call => ShardReadResult.Found(new ShardEntry(call.Key, null, null, resource)),
            };
            setup.ConfigureServices = services => services.AddSingleton<IShardReadBinding>(binding);
        });

    // A Patient whose text pads it to the given size.
    private static byte[] LargeResource(int size)
    {
        string head = """{"resourceType":"Patient","id":"dup","text":{"status":"generated","div":"<div xmlns=\"http://www.w3.org/1999/xhtml\">""";
        string tail = "</div>\"}}";
        return Encoding.UTF8.GetBytes(head + new string('a', size - head.Length - tail.Length) + tail);
    }

    private static async Task<TcpClient> SendRawAsync(SearchHost host, string token)
    {
        Uri server = host.Client.BaseAddress.ShouldNotBeNull();
        var client = new TcpClient { ReceiveBufferSize = 4096 };
        try
        {
            await client.ConnectAsync(server.Host, server.Port, TestContext.Current.CancellationToken);
            byte[] request = Encoding.ASCII.GetBytes($"GET {Read} HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {token}\r\n\r\n");
            await client.GetStream().WriteAsync(request, TestContext.Current.CancellationToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<string> ReadHeadAsync(NetworkStream stream)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (head.Count < 4 || !(head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
        {
            await stream.ReadExactlyAsync(one, TestContext.Current.CancellationToken);
            head.Add(one[0]);
        }

        return Encoding.ASCII.GetString([.. head]);
    }

    private static bool EndsResponse(MemoryStream received, int bodySize)
    {
        byte[] bytes = received.GetBuffer();
        int length = (int)received.Length;
        int headerEnd = IndexOf(bytes, length, "\r\n\r\n"u8);
        return headerEnd >= 0 && length - (headerEnd + 4) >= bodySize;
    }

    private static int IndexOf(byte[] bytes, int length, ReadOnlySpan<byte> pattern) =>
        bytes.AsSpan(0, length).IndexOf(pattern);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            await Task.Delay(50, guard.Token);
        }
    }
}
