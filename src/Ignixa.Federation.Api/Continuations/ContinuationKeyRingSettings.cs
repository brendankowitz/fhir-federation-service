using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>Where the continuation key ring comes from, as chosen by <c>Federation:KeyRing</c> (design §7.4.1).</summary>
internal enum ContinuationKeyRingMode
{
    /// <summary>No settings: the host's own Data Protection setup, or the framework's per-replica defaults.</summary>
    Unset,

    /// <summary>In-memory keys, acknowledged: links die with the process and no other replica can redeem them.</summary>
    Ephemeral,

    /// <summary>A directory shared by every replica, with keys created only under the ring's lock.</summary>
    Shared,
}

/// <summary>The validated <c>Federation:KeyRing</c> settings, with their certificates loaded and checked.</summary>
internal sealed class ContinuationKeyRingSettings
{
    internal const string SectionName = "Federation:KeyRing";

    /// <summary>A certificate this close to expiry is reported, not refused (design §7.4.1).</summary>
    internal static readonly TimeSpan CertificateWarningLead = TimeSpan.FromDays(30);

    private static readonly string[] Fields = ["Mode", "Path", "RevocationsPath", "Certificate", "PreviousCertificates", "AllowUnencryptedKeys"];
    private static readonly string[] CertificateFields = ["Path", "PasswordEnvironmentVariable"];

    private ContinuationKeyRingSettings(
        ContinuationKeyRingMode mode,
        DirectoryInfo? directory,
        DirectoryInfo? revocations,
        X509Certificate2? certificate,
        IReadOnlyList<X509Certificate2> previous,
        bool allowUnencrypted)
    {
        Mode = mode;
        Directory = directory;
        Revocations = revocations;
        Certificate = certificate;
        PreviousCertificates = previous;
        AllowUnencryptedKeys = allowUnencrypted;
    }

    public ContinuationKeyRingMode Mode { get; }

    /// <summary>Gets the shared ring directory, only in <see cref="ContinuationKeyRingMode.Shared"/>.</summary>
    public DirectoryInfo? Directory { get; }

    /// <summary>
    /// Gets the revocation record's directory (<c>RevocationsPath</c>), only in <see cref="ContinuationKeyRingMode.Shared"/>;
    /// <see langword="null"/> when the operator hasn't configured one.
    /// </summary>
    public DirectoryInfo? Revocations { get; }

    /// <summary>Gets the certificate that encrypts new keys at rest, or <see langword="null"/> when keys are stored unencrypted.</summary>
    public X509Certificate2? Certificate { get; }

    /// <summary>Gets the certificates that only decrypt keys written before a certificate change.</summary>
    public IReadOnlyList<X509Certificate2> PreviousCertificates { get; }

    public bool AllowUnencryptedKeys { get; }

    /// <summary>Gets every certificate that can decrypt keys: the current one first.</summary>
    public IEnumerable<X509Certificate2> DecryptionCertificates =>
        Certificate is null ? PreviousCertificates : [Certificate, .. PreviousCertificates];

    /// <summary>Reads and validates the section, loading and checking every certificate.</summary>
    /// <exception cref="InvalidOperationException">The settings are invalid, contradictory, or a certificate is unusable.</exception>
    public static ContinuationKeyRingSettings Read(IConfiguration configuration)
    {
        IConfigurationSection section = configuration.GetSection(SectionName);
        if (!section.Exists())
        {
            return new ContinuationKeyRingSettings(ContinuationKeyRingMode.Unset, null, null, null, [], false);
        }

        if (!string.IsNullOrEmpty(section.Value))
        {
            throw Invalid("expected a section, not a value");
        }

        if (section.GetChildren().FirstOrDefault(s => !Fields.Contains(s.Key, StringComparer.OrdinalIgnoreCase)) is { } unexpected)
        {
            throw Invalid($"unexpected setting '{unexpected.Key}'; expected only Mode, Path, RevocationsPath, Certificate, PreviousCertificates and AllowUnencryptedKeys");
        }

        string? mode = Scalar(section, "Mode");
        string? path = Scalar(section, "Path");
        string? revocations = Scalar(section, "RevocationsPath");
        bool allowUnencrypted = Scalar(section, "AllowUnencryptedKeys") switch
        {
            null => false,
            string value when bool.TryParse(value, out bool parsed) => parsed,
            _ => throw Invalid("AllowUnencryptedKeys must be true or false"),
        };
        IConfigurationSection certificate = section.GetSection("Certificate");
        IConfigurationSection previous = section.GetSection("PreviousCertificates");
        if (!string.IsNullOrEmpty(previous.Value))
        {
            throw Invalid("PreviousCertificates must be a list of certificates");
        }

        if (mode is not null)
        {
            if (!string.Equals(mode, nameof(ContinuationKeyRingMode.Ephemeral), StringComparison.Ordinal))
            {
                throw Invalid("Mode must be Ephemeral, or omitted with a Path");
            }

            if (path is not null || revocations is not null || certificate.Exists() || previous.Exists() || allowUnencrypted)
            {
                throw Invalid("Mode = Ephemeral takes no other settings");
            }

            return new ContinuationKeyRingSettings(ContinuationKeyRingMode.Ephemeral, null, null, null, [], false);
        }

        if (string.IsNullOrEmpty(path) || !System.IO.Path.IsPathFullyQualified(path))
        {
            throw Invalid("Path must be an absolute directory, or set Mode = Ephemeral");
        }

        if (HasDotSegment(path))
        {
            throw Invalid("Path must not contain . or .. segments");
        }

        if (revocations is not null && (revocations.Length == 0 || !System.IO.Path.IsPathFullyQualified(revocations) || HasDotSegment(revocations)))
        {
            throw Invalid("RevocationsPath must be an absolute directory without . or .. segments");
        }

        if (certificate.Exists() == allowUnencrypted)
        {
            throw Invalid(allowUnencrypted
                ? "a Certificate and AllowUnencryptedKeys = true contradict each other"
                : "a Certificate is required to encrypt keys at rest; AllowUnencryptedKeys = true stores them unencrypted");
        }

        if (previous.Exists() && !certificate.Exists())
        {
            throw Invalid("PreviousCertificates require a current Certificate");
        }

        X509Certificate2? current = certificate.Exists() ? Load(certificate, "Certificate") : null;
        X509Certificate2[] older = [.. previous.GetChildren().Select((c, i) => Load(c, $"PreviousCertificates:{i}"))];
        return new ContinuationKeyRingSettings(
            ContinuationKeyRingMode.Shared, new DirectoryInfo(path), revocations is null ? null : new DirectoryInfo(revocations), current, older, allowUnencrypted);
    }

    // DirectoryInfo collapses these lexically, which can disagree with the directory symbolic links really lead to.
    private static bool HasDotSegment(string path) => path.Split('/', '\\').Any(segment => segment is "." or "..");

    private static string? Scalar(IConfigurationSection section, string key)
    {
        IConfigurationSection value = section.GetSection(key);
        return !value.Exists() ? null
            : value.Value is { } text && !value.GetChildren().Any() ? text
            : throw Invalid($"{key} must be a single value");
    }

    private static X509Certificate2 Load(IConfigurationSection section, string name)
    {
        if (!string.IsNullOrEmpty(section.Value) || section.GetChildren().Any(s => !CertificateFields.Contains(s.Key, StringComparer.OrdinalIgnoreCase)))
        {
            throw Invalid($"{name} expects only Path and PasswordEnvironmentVariable");
        }

        string? path = Scalar(section, "Path");
        if (string.IsNullOrEmpty(path) || !System.IO.Path.IsPathFullyQualified(path))
        {
            throw Invalid($"{name}:Path must be an absolute path to a PKCS #12 file");
        }

        string? password = null;
        if (Scalar(section, "PasswordEnvironmentVariable") is { } variable)
        {
            if (variable.Length is 0 or > 255 || char.IsAsciiDigit(variable[0]) || variable.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')
                || Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } secret)
            {
                throw Invalid($"{name}:PasswordEnvironmentVariable must name an environment variable containing the password");
            }

            password = secret;
        }

        X509Certificate2 loaded;
        try
        {
            // An ephemeral key set keeps the private key out of the user's key store; macOS doesn't support it.
            X509KeyStorageFlags flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
            loaded = X509CertificateLoader.LoadPkcs12FromFile(path, password, flags);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            // The exception can name the file or describe the password failure; the setting name is enough.
            throw Invalid($"{name} can't be loaded");
        }

        try
        {
            RequireUsablePrivateKey(loaded, name);
            return loaded;
        }
        catch
        {
            loaded.Dispose();
            throw;
        }
    }

    /// <summary>Proves the certificate can decrypt what it encrypts, as the ring needs to read the keys it writes.</summary>
    private static void RequireUsablePrivateKey(X509Certificate2 certificate, string name)
    {
        using RSA? publicKey = certificate.GetRSAPublicKey();
        if (publicKey is null)
        {
            throw Invalid($"{name} must have an RSA key");
        }

        try
        {
            using RSA? privateKey = certificate.HasPrivateKey ? certificate.GetRSAPrivateKey() : null;
            byte[] probe = RandomNumberGenerator.GetBytes(32);
            if (privateKey is null
                || !privateKey.Decrypt(publicKey.Encrypt(probe, RSAEncryptionPadding.OaepSHA256), RSAEncryptionPadding.OaepSHA256).AsSpan().SequenceEqual(probe))
            {
                throw Invalid($"{name} has no usable private key");
            }
        }
        catch (CryptographicException)
        {
            throw Invalid($"{name} has no usable private key");
        }
    }

    private static InvalidOperationException Invalid(string reason) => new($"{SectionName}: {reason}.");
}
