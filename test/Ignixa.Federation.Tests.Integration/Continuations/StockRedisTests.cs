using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using StackExchange.Redis;

namespace Ignixa.Federation.Tests.Integration.Continuations;

public sealed class StockRedisTests
{
    private const string Section = "Federation:Continuations:Redis:";

    [Fact]
    public void AbsentSection_LeavesSearchReadyWithoutAStore()
    {
        using SearchHost host = SearchHost.Start();
        host.Services.GetService<IContinuationCache>().ShouldBeNull();
        host.Services.GetKeyedService<ConnectionMultiplexer>(StockRedisContinuations.Section).ShouldBeNull();
    }

    [Fact]
    public void RedisSectionOnColdHost_FailsStartupWithoutConnecting()
    {
        using var root = new WebApplicationFactory<Program>();
        using var host = root.WithWebHostBuilder(builder => builder.UseSetting(Section + "Host", "127.0.0.1"));
        Should.Throw<InvalidOperationException>(() => host.Services.GetService<IContinuationCache>())
            .Message.ShouldContain("requires a configured search host");
    }

    [Theory]
    [InlineData("ConnectionString", "sensitive-would-be-connection-string")]
    [InlineData("Host", "first,second")]
    [InlineData("Host", "user:password@localhost")]
    [InlineData("Port", "65536")]
    [InlineData("PasswordEnvironmentVariable", "invalid=reference")]
    [InlineData("Host:child", "invalid-nested-value")]
    public void InvalidConfiguration_FailsWithoutRepeatingValues(string key, string value)
    {
        string variable = "CYPRESS_" + Guid.NewGuid().ToString("N");
        string credential = Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, credential);
        try
        {
            using var ring = new IsolatedKeyRing();
            Exception? error = Record.Exception(() =>
            {
                using SearchHost host = SearchHost.Start(s =>
                {
                    s.WaitForReadiness = false;
                    s.Protection = ring.CreateProvider();
                    s.Settings[Section + "Host"] = "127.0.0.1";
                    s.Settings[Section + "PasswordEnvironmentVariable"] = variable;
                    s.Settings[Section + key] = value;
                });
            });
            StockRedisAssertions.Redacted(error?.ToString() ?? string.Empty, credential);
            StockRedisAssertions.Redacted(error?.ToString() ?? string.Empty, value);
            (error is InvalidOperationException).ShouldBeTrue();
            error!.Message.ShouldContain("Federation:Continuations:Redis");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task ConfiguredUnresponsiveEndpoint_IsUnavailableNotMissing_AndOnlyDegradesReadiness()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string variable = "CYPRESS_" + Guid.NewGuid().ToString("N");
        string credential = Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, credential);
        try
        {
            using SearchHost host = SearchHost.Start(s =>
            {
                s.WaitForReadiness = false;
                s.Settings[Section + "Host"] = "127.0.0.1";
                s.Settings[Section + "Port"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
                s.Settings[Section + "PasswordEnvironmentVariable"] = variable;
            });
            CancellationToken token = TestContext.Current.CancellationToken;
            await StockRedisAssertions.OnlyRedisIsDegradedAsync(host, credential);

            // The replica stays in service: a search whose link fits inline needs no store, and pages.
            SearchResult first = await host.GetAsync("/Patient?name=Orchid&_count=1");
            first.StatusCode.ShouldBe(HttpStatusCode.OK, first.Body);
            (await host.FollowAsync(first.Link("next").ShouldNotBeNull())).StatusCode.ShouldBe(HttpStatusCode.OK);

            IContinuationCache cache = host.Services.GetRequiredService<IContinuationCache>();
            cache.ShouldBeOfType<RedisContinuationCache>();
            await StockRedisAssertions.UnavailableAsync(() => cache.GetAsync("private-key", token), credential);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            using TcpClient peer = await listener.AcceptTcpClientAsync(deadline.Token);
            // Inspect only the TLS handshake record prefix; never include wire bytes in assertion output.
            byte[] prefix = new byte[2];
            await peer.GetStream().ReadExactlyAsync(prefix, deadline.Token);
            bool startsTlsHandshake = prefix[0] == 0x16 && prefix[1] == 0x03;
            startsTlsHandshake.ShouldBeTrue("The stock Redis client must start with a TLS handshake record.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task Tunnel_OnlyDialsTheConfiguredEndpoint()
    {
        var allowed = new IPEndPoint(IPAddress.Loopback, 6380);
        var tunnel = new StockRedisTlsEndpoint(allowed, allowed.Address.ToString(), null);
        CancellationToken token = TestContext.Current.CancellationToken;
        (await tunnel.GetSocketConnectEndpointAsync(allowed, token)).ShouldBe(allowed);
        (await tunnel.GetSocketConnectEndpointAsync(new IPEndPoint(IPAddress.Loopback, 6381), token)).ShouldBeNull();
        (await tunnel.GetSocketConnectEndpointAsync(new DnsEndPoint("localhost", allowed.Port), token)).ShouldBeNull();
    }
}
