using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Shouldly;
using Xunit;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// A case's shard sends are counted per execution, so sends from an earlier execution of a case with the same id (the
/// two unique-id scenarios share their Patient case ids) can never satisfy a later execution that sends nothing.
/// </summary>
public sealed class CaseSendsTests
{
    [Fact]
    public async Task APriorExecutionsSends_NeverCountForALaterExecutionOfTheSameCase()
    {
        int port = ClosedPort();
        string earlier = CaseSends.NewExecution("uid.patient.name");
        await SendUnderAsync(earlier, port);

        string later = CaseSends.NewExecution("uid.patient.name");

        CaseSends.For(earlier).ShouldBe(1, "the earlier execution's own send is counted");
        CaseSends.For(later).ShouldBe(0, "the later execution sent nothing");
    }

    [Fact]
    public async Task EveryPageOfOneExecution_CountsTowardsThatExecution()
    {
        int port = ClosedPort();
        string execution = CaseSends.NewExecution("ref.chain.name.paged");

        await SendUnderAsync(execution, port);
        await SendUnderAsync(execution, port);

        CaseSends.For(execution).ShouldBe(2);
    }

    // A request handled under the execution's baggage, as the gateway's request activity carries it, sends one request.
    private static async Task SendUnderAsync(string execution, int port)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/");
        CaseSends.Tag(request, execution);
        using var handling = new Activity("handling");
        handling.AddBaggage("oracle-case", Uri.EscapeDataString(execution)).Start();
        using var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) };
        using var client = new HttpClient(handler, disposeHandler: false);
        await Should.ThrowAsync<HttpRequestException>(() => client.GetAsync(new Uri($"https://127.0.0.1:{port}/fhir/Patient"), TestContext.Current.CancellationToken));
    }

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
