using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Ignixa.Federation.Api.Search;
using StackExchange.Redis;

namespace Ignixa.Federation.Api.Continuations;

internal static class StockRedisContinuations
{
    internal const string Section = "Federation:Continuations:Redis";

    internal static void AddStockRedisContinuations(this WebApplicationBuilder builder)
    {
        IConfigurationSection? section = builder.Configuration.GetSection("Federation:Continuations").GetChildren()
            .FirstOrDefault(s => s.Key.Equals("Redis", StringComparison.OrdinalIgnoreCase));
        if (section is null)
        {
            return;
        }

        if (!builder.Services.Any(s => s.ServiceType == typeof(SearchHostSettings)))
        {
            throw Invalid("requires a configured search host");
        }

        ConfigurationOptions options = Read(section);
        builder.Services.AddKeyedSingleton(Section, options);
        builder.Services.AddKeyedSingleton(Section, (services, _) =>
        {
            // The container owns exactly one reconnecting multiplexer. Do not send queued operations on recovery.
            try
            {
                return ConnectionMultiplexer.Connect(services.GetRequiredKeyedService<ConfigurationOptions>(Section));
            }
            catch (RedisException)
            {
                throw new ContinuationCacheUnavailableException();
            }
        });
        builder.Services.AddSingleton<IContinuationCache>(services => new RedisContinuationCache(
            StockRedisDatabase.Guard(services.GetRequiredKeyedService<ConnectionMultiplexer>(Section).GetDatabase(0)),
            ContinuationTokenService.DefaultMaxCachedPlaintextBytes + ContinuationProtector.ProtectionOverheadAllowance));
        builder.Services.AddHealthChecks().AddCheck<StockRedisReadiness>("continuation-redis", tags: ["ready"],
            timeout: TimeSpan.FromSeconds(5));
    }

    private static ConfigurationOptions Read(IConfigurationSection section)
    {
        string[] fields = ["Host", "Port", "PasswordEnvironmentVariable"];
        if (!string.IsNullOrEmpty(section.Value) || section.GetChildren().Any(s => !fields.Contains(s.Key, StringComparer.OrdinalIgnoreCase)
            || s.Value is null || s.GetChildren().Any()))
        {
            throw Invalid("expected only scalar Host, Port and PasswordEnvironmentVariable settings");
        }

        string? host = section["Host"];
        if (string.IsNullOrEmpty(host) || host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':'))
            || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw Invalid("Host must be one DNS name or IP address");
        }

        if (!int.TryParse(section["Port"] ?? "6380", NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            || port is < 1 or > 65535)
        {
            throw Invalid("Port must be a TCP port");
        }

        string? variable = section["PasswordEnvironmentVariable"];
        if (string.IsNullOrEmpty(variable) || variable.Length > 255 || char.IsAsciiDigit(variable[0])
            || variable.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')
            || Environment.GetEnvironmentVariable(variable) is not { } password || string.IsNullOrWhiteSpace(password))
        {
            throw Invalid("PasswordEnvironmentVariable must name an environment variable containing the credential");
        }

        EndPoint endpoint = IPAddress.TryParse(host, out IPAddress? ip) ? new IPEndPoint(ip, port) : new DnsEndPoint(host, port);
        var options = new ConfigurationOptions
        {
            EndPoints = { endpoint },
            Password = password,
            // The tunnel supplies the authenticated TLS stream, not a plaintext stream to wrap a second time.
            Ssl = false,
            SslClientAuthenticationOptions = target => new SslClientAuthenticationOptions
            {
                TargetHost = target,
                CertificateRevocationCheckMode = X509RevocationMode.Online,
            },
            Protocol = RedisProtocol.Resp2,
            AbortOnConnectFail = false,
            BacklogPolicy = BacklogPolicy.FailFast,
            ConnectRetry = 1,
            ConnectTimeout = 1500,
            SyncTimeout = 1500,
            AsyncTimeout = 1500,
            ConfigurationChannel = string.Empty,
            TieBreaker = string.Empty,
        };
        options.Tunnel = new StockRedisTlsEndpoint(endpoint, () => options.SslClientAuthenticationOptions(host)!);
        return options;
    }

    private static InvalidOperationException Invalid(string reason) => new($"{Section}: {reason}.");
}
