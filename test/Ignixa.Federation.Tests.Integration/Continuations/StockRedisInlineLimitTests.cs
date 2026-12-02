using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Ignixa.Federation.Tests.Integration.Search;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Continuations;

public sealed class StockRedisInlineLimitTests : IDisposable
{
    private const string InlineLimit = "Federation:Tokens:MaxInlineTokenBytes";
    private const string Redis = "Federation:Continuations:Redis";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _variable = "LIMIT_" + Guid.NewGuid().ToString("N");
    private readonly string _credential = Guid.NewGuid().ToString("N");

    public StockRedisInlineLimitTests()
    {
        _listener.Start();
        Environment.SetEnvironmentVariable(_variable, _credential);
    }

    [Theory]
    [InlineData("262145")]
    [InlineData("not-an-integer-private-value")]
    public async Task IncompatibleLimit_RejectsColdCatalogStartupWithoutDialing(string limit)
    {
        await using var catalog = new CatalogBackendRig();
        using var ring = new IsolatedKeyRing();
        Exception? error = Record.Exception(() =>
        {
            using SearchHost host = catalog.Start(setup =>
            {
                setup.Protection = ring.CreateProvider();
                Configure(setup, limit, redis: true);
            });
        });

        (error is InvalidOperationException).ShouldBeTrue("Stock Redis must reject the inline limit at startup.");
        string diagnostic = error!.ToString();
        foreach (string value in new[] { _credential, _variable, "127.0.0.1", Port, limit })
        {
            StockRedisAssertions.Redacted(diagnostic, value);
        }

        error.Message.ShouldContain(InlineLimit);
        error.Message.ShouldContain(Redis);
        _listener.Pending().ShouldBeFalse();
    }

    [Theory]
    [InlineData("262144", true)]
    [InlineData("262145", false)]
    public async Task CompatibleLimit_PreparesSearch(string limit, bool redis)
    {
        using SearchHost host = SearchHost.Start(setup => Configure(setup, limit, redis));
        (await host.GetAsync("/metadata", token: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        _listener.Pending().ShouldBe(redis);
    }

    // Keep the configured port text distinct from substrings of the public byte ceiling.
    private string Port => ((IPEndPoint)_listener.LocalEndpoint).Port.ToString("D6", CultureInfo.InvariantCulture);

    private void Configure(SearchHostSetup setup, string limit, bool redis)
    {
        setup.Settings[InlineLimit] = limit;
        setup.WaitForReadiness = false;
        if (redis)
        {
            setup.Settings[Redis + ":Host"] = "127.0.0.1";
            setup.Settings[Redis + ":Port"] = Port;
            setup.Settings[Redis + ":PasswordEnvironmentVariable"] = _variable;
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_variable, null);
        _listener.Dispose();
    }
}
