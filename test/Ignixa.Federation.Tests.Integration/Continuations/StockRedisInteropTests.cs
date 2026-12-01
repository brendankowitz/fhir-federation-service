using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using StackExchange.Redis;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>Opt in with a path to a TLS-enabled redis-server executable, never a connection string or port.
/// Each test owns the process, keys, private CA and credential. No machine trust or services are changed.</summary>
public sealed class StockRedisInteropTests
{
    private const string PagedQuery = "/Patient?name=Orchid&_count=1";

    [Fact]
    [SuppressMessage("Performance", "CA1849:Call async methods when in an async method", Justification = "Exercise both synchronous and asynchronous adapter paths.")]
    public async Task PrivateTlsPrimary_ServesAdapterOperations_LosesReadinessAndRecoversOnSameHost()
    {
        using var fixture = new PrivateRedis();
        await fixture.StartAsync(disableInfo: true);
        using SearchHost host = fixture.Host(trustRoot: true);
        (await StatusAsync(host, "/health/live")).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(host, "/health/ready")).ShouldBe(HttpStatusCode.ServiceUnavailable);
        await AssertNoBookmarkAsync(host);
        fixture.Stop();
        await fixture.StartAsync();
        await host.WaitForReadinessAsync();
        SearchResult page = await host.GetAsync(PagedQuery);
        page.StatusCode.ShouldBe(HttpStatusCode.OK);
        string bookmark = page.Link("next").ShouldNotBeNull();
        new Uri(bookmark).Query.StartsWith("?ct=r1.", StringComparison.Ordinal).ShouldBeTrue();
        (await host.FollowAsync(bookmark)).StatusCode.ShouldBe(HttpStatusCode.OK);
        IContinuationCache cache = host.Services.GetRequiredService<IContinuationCache>();
        var expiry = new DistributedCacheEntryOptions { AbsoluteExpiration = DateTimeOffset.UtcNow.AddMinutes(2) };
        CancellationToken token = TestContext.Current.CancellationToken;
        await cache.SetAsync("owned", [42], expiry, token);
        cache.Get("owned").ShouldBe([42]);
        (await cache.TryShortenExpiryAsync("owned", TimeSpan.FromSeconds(30), token)).ShouldBeTrue();
        cache.Remove("owned");
        (await cache.GetAsync("owned", token)).ShouldBeNull();
        cache.Set("owned", [1], expiry);

        fixture.Stop();
        (await StatusAsync(host, "/health/live")).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(host, "/health/ready")).ShouldBe(HttpStatusCode.ServiceUnavailable);
        await AssertNoBookmarkAsync(host);
        (await host.FollowAsync(bookmark)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        await Should.ThrowAsync<ContinuationCacheUnavailableException>(() => cache.GetAsync("owned", token));
        await Should.ThrowAsync<ContinuationCacheUnavailableException>(() => cache.SetAsync("new", [2], expiry, token));

        await fixture.StartAsync();
        await host.WaitForReadinessAsync();
        (await host.FollowAsync(bookmark)).StatusCode.ShouldBe(HttpStatusCode.Gone);
        (await cache.GetAsync("owned", token)).ShouldBeNull(); // persistence disabled; never an in-memory fallback
        await cache.SetAsync("new", [3], expiry, token);
        (await cache.GetAsync("new", token)).ShouldBe([3]);
    }

    [Theory]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    public async Task FailedServerOrClientAuthentication_NeverMakesTheStoreUsable(bool trustRoot, bool correctPassword, bool correctName, bool requiresPassword)
    {
        using var fixture = new PrivateRedis(correctName);
        await fixture.StartAsync(requiresPassword: requiresPassword);
        using SearchHost host = fixture.Host(trustRoot, correctPassword);
        (await StatusAsync(host, "/health/live")).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(host, "/health/ready")).ShouldBe(HttpStatusCode.ServiceUnavailable);
        IContinuationCache cache = host.Services.GetRequiredService<IContinuationCache>();
        await Should.ThrowAsync<ContinuationCacheUnavailableException>(() => cache.GetAsync("owned", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task IncompatibleInfoAtThePointOfWrite_RefusesBeforeStoringAnything()
    {
        using var fixture = new PrivateRedis();
        await fixture.StartAsync();
        using SearchHost host = fixture.Host(trustRoot: true);
        await host.WaitForReadinessAsync();
        IDatabase database = host.Services.GetRequiredKeyedService<ConnectionMultiplexer>(StockRedisContinuations.Section).GetDatabase(0);
        (IDatabase staged, ScriptPrefixingDatabase script) = ScriptPrefixingDatabase.Over(database);
        var cache = new RedisContinuationCache(StockRedisDatabase.Guard(staged), 10);
        // Change just INFO as observed inside one command. Don't actually configure replication or join a cluster.
        const string supported = "# Server\r\nredis_version:7.0.0\r\nredis_mode:standalone\r\n# Replication\r\nrole:master\r\nconnected_slaves:0\r\nmaster_failover_state:no-failover\r\nsecond_repl_offset:-1\r\n";
        string[] reports =
        [
            supported.Replace("7.0.0", "6.2.0", StringComparison.Ordinal),
            supported.Replace("7.0.0", "7.invalid", StringComparison.Ordinal),
            supported.Replace("standalone", "cluster", StringComparison.Ordinal),
            supported.Replace("standalone", "sentinel", StringComparison.Ordinal),
            supported.Replace("role:master", "role:slave", StringComparison.Ordinal),
            supported.Replace("connected_slaves:0", "connected_slaves:1", StringComparison.Ordinal),
            supported.Replace("no-failover", "waiting-for-sync", StringComparison.Ordinal),
            supported.Replace("second_repl_offset:-1", "second_repl_offset:3100", StringComparison.Ordinal),
            supported.Replace("connected_slaves:0", "", StringComparison.Ordinal),
        ];
        var expiry = new DistributedCacheEntryOptions { AbsoluteExpiration = DateTimeOffset.UtcNow.AddMinutes(1) };
        foreach (string report in reports.Prepend(supported))
        {
            string literal = report.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
            script.Prefix = $"local native = redis; local redis = {{error_reply=native.error_reply, call=function(cmd, ...) if cmd == 'INFO' then return '{literal}' else return native.call(cmd, ...) end end}}";
            if (report == supported)
            {
                await cache.SetAsync("control", [1], expiry, TestContext.Current.CancellationToken);
                (await database.KeyExistsAsync("control")).ShouldBeTrue();
                continue;
            }

            await Should.ThrowAsync<ContinuationCacheUnavailableException>(() => cache.SetAsync("refused", [1], expiry, TestContext.Current.CancellationToken));
            (await database.KeyExistsAsync("refused")).ShouldBeFalse();
        }
    }

    private static async Task<HttpStatusCode> StatusAsync(SearchHost host, string path)
    {
        using HttpResponseMessage response = await host.Client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    private static async Task AssertNoBookmarkAsync(SearchHost host)
    {
        SearchResult result = await host.GetAsync(PagedQuery);
        result.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        result.IssueCode.ShouldBe("transient");
        result.Link("next").ShouldBeNull();
    }

    private sealed class PrivateRedis : IDisposable
    {
        private readonly string _binary;
        private readonly DirectoryInfo _directory;
        private readonly string _variable = "CYPRESS_" + Guid.NewGuid().ToString("N");
        private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        private readonly X509Certificate2 _root;
        private readonly int _port;
        private Process? _process;

        public PrivateRedis(bool correctName = true)
        {
            string? binary = Environment.GetEnvironmentVariable("CYPRESS_PRIVATE_REDIS_EXECUTABLE");
            Assert.SkipWhen(binary is null, "No private Redis executable supplied; no live stock Redis behaviour validated.");
            _binary = Path.GetFullPath(binary!);
            _directory = Directory.CreateTempSubdirectory("stock-redis-");
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            _port = ((IPEndPoint)reservation.LocalEndpoint).Port;

            using RSA caKey = RSA.Create(2048);
            var ca = new CertificateRequest("CN=Private fixture CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            _root = ca.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            using RSA key = RSA.Create(2048);
            var leaf = new CertificateRequest("CN=Private server", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(correctName ? IPAddress.Loopback : IPAddress.IPv6Loopback);
            leaf.CertificateExtensions.Add(names.Build());
            using X509Certificate2 certificate = leaf.Create(_root, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1), [1]);
            File.WriteAllText(Path.Combine(_directory.FullName, "ca.pem"), _root.ExportCertificatePem());
            File.WriteAllText(Path.Combine(_directory.FullName, "server.pem"), certificate.ExportCertificatePem());
            File.WriteAllText(Path.Combine(_directory.FullName, "key.pem"), key.ExportPkcs8PrivateKeyPem());
        }

        public async Task StartAsync(bool disableInfo = false, bool requiresPassword = true)
        {
            var start = new ProcessStartInfo(_binary)
            {
                WorkingDirectory = _directory.FullName,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "-" },
            };
            _process = Process.Start(start) ?? throw new InvalidOperationException("Private server did not start.");
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _process.OutputDataReceived += (_, line) =>
            {
                if (line.Data is null)
                {
                    ready.TrySetException(new InvalidOperationException("Private server exited before listening."));
                }
                else if (line.Data.Contains("Ready to accept connections", StringComparison.OrdinalIgnoreCase))
                {
                    ready.TrySetResult();
                }
            };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            await _process.StandardInput.WriteLineAsync(FormattableString.Invariant($"""
                bind 127.0.0.1
                port 0
                tls-port {_port}
                tls-cert-file server.pem
                tls-key-file key.pem
                tls-ca-cert-file ca.pem
                tls-auth-clients no
                save ""
                appendonly no
                {(requiresPassword ? "requirepass " + _password : string.Empty)}
                {(disableInfo ? "rename-command INFO \"\"" : string.Empty)}
                """));
            _process.StandardInput.Close();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        public SearchHost Host(bool trustRoot, bool correctPassword = true)
        {
            Environment.SetEnvironmentVariable(_variable, correctPassword ? _password : Guid.NewGuid().ToString("N"));
            return SearchHost.Start(s =>
            {
                s.WaitForReadiness = false;
                s.Settings["Federation:Tokens:MaxInlineTokenBytes"] = "256";
                const string prefix = StockRedisContinuations.Section + ":";
                s.Settings[prefix + "Host"] = "127.0.0.1";
                s.Settings[prefix + "Port"] = _port.ToString(CultureInfo.InvariantCulture);
                s.Settings[prefix + "PasswordEnvironmentVariable"] = _variable;
                if (trustRoot)
                {
                    s.ConfigureServices = services =>
                    {
                        // Test-local CA trust only; no permissive certificate callback or change to machine trust.
                        var options = (ConfigurationOptions)services.Single(d => Equals(d.ServiceKey, StockRedisContinuations.Section)
                            && d.ServiceType == typeof(ConfigurationOptions)).KeyedImplementationInstance!;
                        options.SslClientAuthenticationOptions = target => new SslClientAuthenticationOptions
                        {
                            TargetHost = target,
                            CertificateChainPolicy = new X509ChainPolicy
                            {
                                TrustMode = X509ChainTrustMode.CustomRootTrust,
                                CustomTrustStore = { _root },
                                RevocationMode = X509RevocationMode.NoCheck,
                            },
                        };
                    };
                }
            });
        }

        public void Stop()
        {
            if (_process is not null)
            {
                if (!_process.HasExited)
                {
                    _process.Kill();
                    _process.WaitForExit();
                }

                _process.Dispose();
                _process = null;
            }
        }

        public void Dispose()
        {
            Stop();
            _root.Dispose();
            Environment.SetEnvironmentVariable(_variable, null);
            _directory.Delete(recursive: true);
        }
    }
}
