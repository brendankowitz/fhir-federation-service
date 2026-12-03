using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using StackExchange.Redis;
using StackExchange.Redis.Configuration;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>Returns only a TLS stream for the configured endpoint on which Redis has demanded authentication.
/// The client's built-in AUTH is fire-and-forget: configuring a password alone permits a nopass server.</summary>
internal sealed class StockRedisTlsEndpoint(EndPoint allowed, string host, X509Certificate2? anchor) : Tunnel
{
    private static readonly byte[] Ping = "*1\r\n$4\r\nPING\r\n"u8.ToArray();
    private static readonly byte[] NoAuth = "-NOAUTH Authentication required.\r\n"u8.ToArray();

    // Called before socket creation, including for learned endpoints and on reconnect.
    public override ValueTask<EndPoint?> GetSocketConnectEndpointAsync(EndPoint endpoint, CancellationToken cancellationToken) =>
        new(allowed.Equals(endpoint) ? allowed : null);

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The tunnel transfers its stream to the client on success and disposes it on every failure.")]
    public override async ValueTask<Stream?> BeforeAuthenticateAsync(
        EndPoint endpoint, ConnectionType connectionType, Socket? socket, CancellationToken cancellationToken)
    {
        if (socket is null || !allowed.Equals(endpoint))
        {
            throw new InvalidOperationException("Redis endpoint refused.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var stream = new SslStream(new NetworkStream(socket, ownsSocket: false));
        try
        {
            var tls = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                CertificateRevocationCheckMode = X509RevocationMode.Online,
            };
            if (anchor is not null)
            {
                tls.CertificateChainPolicy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { anchor },
                    RevocationMode = X509RevocationMode.Online,
                };
            }

            await stream.AuthenticateAsClientAsync(tls, deadline.Token);
            await stream.WriteAsync(Ping, deadline.Token);
            byte[] reply = new byte[NoAuth.Length];
            for (int offset = 0; offset < reply.Length;)
            {
                int read = await stream.ReadAsync(reply.AsMemory(offset), deadline.Token);
                if (read == 0 || !reply.AsSpan(offset, read).SequenceEqual(NoAuth.AsSpan(offset, read)))
                {
                    throw new InvalidOperationException("Redis did not require authentication.");
                }

                offset += read;
            }

            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }
}
