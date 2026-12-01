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
        Environment.SetEnvironmentVariable(variable, Guid.NewGuid().ToString("N"));
        try
        {
            using var ring = new IsolatedKeyRing();
            InvalidOperationException error = Should.Throw<InvalidOperationException>(() =>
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
            error.Message.ShouldContain("Federation:Continuations:Redis");
            error.ToString().ShouldNotContain(value);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task ConfiguredUnresponsiveEndpoint_IsUnavailableNotMissing_AndOnlyFailsReady()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string variable = "CYPRESS_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, Guid.NewGuid().ToString("N"));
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
            using HttpResponseMessage live = await host.Client.GetAsync(new Uri("/health/live", UriKind.Relative), token);
            live.StatusCode.ShouldBe(HttpStatusCode.OK);
            IContinuationCache cache = host.Services.GetRequiredService<IContinuationCache>();
            cache.ShouldBeOfType<RedisContinuationCache>();
            ConfigurationOptions options = host.Services.GetRequiredKeyedService<ConfigurationOptions>(StockRedisContinuations.Section);
            var allowed = (IPEndPoint)listener.LocalEndpoint;
            (await options.Tunnel!.GetSocketConnectEndpointAsync(allowed, token)).ShouldBe(allowed);
            (await options.Tunnel.GetSocketConnectEndpointAsync(new IPEndPoint(IPAddress.Loopback, allowed.Port == 1 ? 2 : 1), token)).ShouldBeNull();
            (await options.Tunnel.GetSocketConnectEndpointAsync(new DnsEndPoint("localhost", allowed.Port), token)).ShouldBeNull();
            using HttpResponseMessage ready = await host.Client.GetAsync(new Uri("/health/ready", UriKind.Relative), token);
            ready.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            await Should.ThrowAsync<ContinuationCacheUnavailableException>(() => cache.GetAsync("private-key", token));
            listener.Pending().ShouldBeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }
}
