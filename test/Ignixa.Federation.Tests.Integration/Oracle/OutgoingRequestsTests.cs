using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Shouldly;
using Xunit;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// A cold host is accepted only with evidence that its admission ran the Patient replay probe. The evidence comes from
/// .NET's own HTTP diagnostics: each outgoing request, with the bearer credential the sender attached.
/// </summary>
public sealed class OutgoingRequestsTests
{
    [Fact]
    public async Task ASortedPatientSearch_UnderACredential_CountsAsThatSendersReplayProbe_AndNothingElseDoes()
    {
        OutgoingRequests requests = OutgoingRequests.Instance; // subscribed before the first request it must see
        int port = ClosedPort();
        string authority = $"127.0.0.1:{port}";
        string probe = $"probe-{Guid.NewGuid():N}";
        string other = $"other-{Guid.NewGuid():N}";
        using var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) };
        using var client = new HttpClient(handler, disposeHandler: false);

        await SendAsync(client, $"https://{authority}/tenant/1/Patient?_sort=_lastUpdated&_count=1", probe);
        await SendAsync(client, $"https://{authority}/tenant/1/Patient?_count=1", other);
        await SendAsync(client, $"https://{authority}/tenant/1/Observation?_sort=_lastUpdated&_count=1", other);

        requests.SentReplayProbe(probe, authority).ShouldBeTrue();
        requests.SentReplayProbe(probe, "127.0.0.1:1").ShouldBeFalse("another shard was never probed");
        requests.SentReplayProbe(other, authority).ShouldBeFalse("neither request is a sorted Patient search");
        requests.SentReplayProbe($"never-{Guid.NewGuid():N}", authority).ShouldBeFalse();
    }

    // The request is recorded as it starts; the closed port then refuses it.
    private static async Task SendAsync(HttpClient client, string url, string credential)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        await Should.ThrowAsync<HttpRequestException>(() => client.SendAsync(request, TestContext.Current.CancellationToken));
    }

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
