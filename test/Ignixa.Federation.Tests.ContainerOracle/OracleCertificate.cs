using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ignixa.Federation.Tests.ContainerOracle;

/// <summary>
/// A run's own TLS identity for the shard containers: a self-signed server certificate for <c>127.0.0.1</c>, handed to
/// each container as Kestrel's default certificate, and trusted by the gateway and the harness as their only root.
/// Nothing is added to any trust store, and nothing is written outside the containers.
/// </summary>
internal sealed class OracleCertificate : IDisposable
{
    /// <summary>Where each container finds the certificate.</summary>
    public const string ContainerPath = "/certs/shard.pfx";

    private OracleCertificate(byte[] pfx, string password, X509Certificate2 trust)
    {
        Pfx = pfx;
        Password = password;
        Trust = trust;
    }

    /// <summary>Gets the PKCS#12 bundle with the private key, protected by <see cref="Password"/>.</summary>
    public byte[] Pfx { get; }

    public string Password { get; }

    /// <summary>Gets the public certificate, the only root the gateway and the harness trust.</summary>
    public X509Certificate2 Trust { get; }

    public static OracleCertificate Create()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=container-oracle.synthetic", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(3));

        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        return new OracleCertificate(
            certificate.Export(X509ContentType.Pkcs12, password),
            password,
            X509CertificateLoader.LoadCertificate(certificate.RawData));
    }

    /// <summary>The Kestrel settings that make a container serve this certificate by default, in both configuration spellings.</summary>
    public IReadOnlyDictionary<string, string> KestrelEnvironment() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Kestrel__Certificates__Default__Path"] = ContainerPath,
        ["Kestrel__Certificates__Default__Password"] = Password,
        ["ASPNETCORE_Kestrel__Certificates__Default__Path"] = ContainerPath,
        ["ASPNETCORE_Kestrel__Certificates__Default__Password"] = Password,
    };

    public void Dispose() => Trust.Dispose();
}
