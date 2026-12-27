using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Shards;

/// <summary>
/// The validated, immutable set of shards (design spec §4.2): lookups, the registry version and full URLs. Safe to
/// share across threads.
/// </summary>
public sealed class ShardRegistry
{
    private const string ShardsPath = "Federation:Shards";

    private readonly Dictionary<ShardId, ShardDescriptor> _byId;
    private readonly Dictionary<ShardAlias, ShardDescriptor> _byAlias;

    private ShardRegistry(ShardDescriptor[] shards)
    {
        Shards = Array.AsReadOnly(shards);
        _byId = shards.ToDictionary(s => s.Id);
        _byAlias = shards.ToDictionary(s => s.Alias);
        Version = Digest(shards);
    }

    /// <summary>Gets the shards in ordinal order; the ordinal is the zero-based position in configuration.</summary>
    public IReadOnlyList<ShardDescriptor> Shards { get; }

    /// <summary>
    /// Gets the registry version: 64 lowercase hex characters of a SHA-256 over every shard's id, alias, canonical
    /// base URL, canonical link aliases, profile name and ordinal (design spec §4.2). Auth is excluded, so rotating a
    /// credential does not invalidate continuation tokens. The encoding is a compatibility contract.
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// Validates configured shards and builds a registry with writes disabled: every <see cref="ShardOptions.WriteAuth"/> is
    /// ignored. Shard count above the soft limit is not an error here.
    /// </summary>
    /// <param name="shards">The configured shards, in ordinal order. Copied.</param>
    /// <param name="profiles">The backend profiles a shard may name, with unique names.</param>
    /// <param name="registry">The registry, when the configuration is valid.</param>
    /// <param name="errors">
    /// Every problem, each prefixed with its configuration path (for example <c>Federation:Shards:1:Alias: ...</c>);
    /// empty on success. Auth values are never echoed.
    /// </param>
    /// <returns><see langword="true"/> when the configuration is valid.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shards"/> or <paramref name="profiles"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="profiles"/> holds a <see langword="null"/> or a repeated name.</exception>
    public static bool TryCreate(
        IEnumerable<ShardOptions> shards,
        IEnumerable<BackendProfile> profiles,
        [NotNullWhen(true)] out ShardRegistry? registry,
        out IReadOnlyList<string> errors) =>
        TryCreate(shards, profiles, writesEnabled: false, out registry, out errors);

    /// <summary>
    /// Validates configured shards and builds a registry, reading write credentials only when
    /// <paramref name="writesEnabled"/>. Shard count above the soft limit is not an error here.
    /// </summary>
    /// <param name="shards">The configured shards, in ordinal order. Copied.</param>
    /// <param name="profiles">The backend profiles a shard may name, with unique names.</param>
    /// <param name="writesEnabled">
    /// Whether writes are enabled (vNext V1). Only then is each shard's <see cref="ShardOptions.WriteAuth"/> parsed and
    /// validated, including that it names a different principal from <c>Auth</c>; otherwise it is ignored, so stale write
    /// settings can neither fail the registry nor appear on a descriptor. The version never depends on it.
    /// </param>
    /// <param name="registry">The registry, when the configuration is valid.</param>
    /// <param name="errors">
    /// Every problem, each prefixed with its configuration path (for example <c>Federation:Shards:1:Alias: ...</c>);
    /// empty on success. Auth values are never echoed.
    /// </param>
    /// <returns><see langword="true"/> when the configuration is valid.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shards"/> or <paramref name="profiles"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="profiles"/> holds a <see langword="null"/> or a repeated name.</exception>
    public static bool TryCreate(
        IEnumerable<ShardOptions> shards,
        IEnumerable<BackendProfile> profiles,
        bool writesEnabled,
        [NotNullWhen(true)] out ShardRegistry? registry,
        out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(shards);
        ArgumentNullException.ThrowIfNull(profiles);
        return Validate(shards, IndexProfiles(profiles), writesEnabled, out registry, out errors);
    }

    /// <summary>
    /// Runs every check <see cref="TryCreate(IEnumerable{ShardOptions}, IEnumerable{BackendProfile}, bool, out ShardRegistry?, out IReadOnlyList{string})"/>
    /// runs that needs no backend profile: each shard's id, alias, base URL and link aliases (and their uniqueness), its
    /// credential, and, when <paramref name="writesEnabled"/>, its write credential and its separation from the read one.
    /// A caller runs it before resolving anything that needs profiles, so a profile source can never mask these failures.
    /// </summary>
    /// <param name="shards">The configured shards, in ordinal order.</param>
    /// <param name="writesEnabled">Whether write credentials are read, as for <c>TryCreate</c>.</param>
    /// <returns>Every problem, each prefixed with its configuration path, as <c>TryCreate</c> reports it; empty when none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shards"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<string> CheckWithoutProfiles(IEnumerable<ShardOptions> shards, bool writesEnabled)
    {
        ArgumentNullException.ThrowIfNull(shards);
        _ = Validate(shards, profilesByName: null, writesEnabled, out _, out IReadOnlyList<string> errors);
        return errors;
    }

    // Without profiles, nothing that needs one is checked and no registry is built.
    private static bool Validate(
        IEnumerable<ShardOptions> shards,
        Dictionary<string, BackendProfile>? profilesByName,
        bool writesEnabled,
        [NotNullWhen(true)] out ShardRegistry? registry,
        out IReadOnlyList<string> errors)
    {
        ShardOptions?[] input = [.. shards];
        var found = new List<string>();
        if (input.Length == 0)
        {
            found.Add($"{ShardsPath}: at least one shard is required.");
        }

        var ids = new Dictionary<ShardId, int>();
        var aliases = new Dictionary<ShardAlias, int>();
        var claimedBases = new List<ClaimedBase>();
        var descriptors = new ShardDescriptor[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            string path = $"{ShardsPath}:{i}";
            if (input[i] is not { } options)
            {
                found.Add($"{path}: must not be null.");
                continue;
            }

            ShardId? id = ParseUnique(options.Id, ShardId.TryParse, ShardId.Validate, ids, i, "Id", found);
            ShardAlias? alias = ParseUnique(options.Alias, ShardAlias.TryParse, ShardAlias.Validate, aliases, i, "Alias", found);
            string? baseUrl = ClaimBase(options.BaseUrl, i, $"{path}:BaseUrl", claimedBases, found);
            var linkBaseAliases = new List<string>(options.LinkBaseAliases.Count);
            for (int j = 0; j < options.LinkBaseAliases.Count; j++)
            {
                if (ClaimBase(options.LinkBaseAliases[j], i, $"{path}:LinkBaseAliases:{j}", claimedBases, found) is { } linkBaseAlias)
                {
                    linkBaseAliases.Add(linkBaseAlias);
                }
            }

            // An omitted or blank profile fails without any profile; membership is checked only once the profiles are known.
            BackendProfile? profile = null;
            if (string.IsNullOrWhiteSpace(options.Profile)
                || (profilesByName is not null && !profilesByName.TryGetValue(options.Profile, out profile)))
            {
                found.Add($"{path}:Profile: must name a supplied backend profile.");
                profile = null;
            }

            ShardAuth? auth = ShardAuth.Parse(options.Auth, $"{path}:Auth", found);

            // The mutation identity (vNext V1) is read only when writes are enabled. Disabled, a stale or invalid value is
            // inert and never reaches a descriptor.
            ShardAuth? writeAuth = null;
            bool writeAuthValid = true;
            if (writesEnabled && options.WriteAuth is not null)
            {
                (writeAuth, writeAuthValid) = ParseWriteAuth(options.WriteAuth, auth, path, found);
            }

            if (id is not null && alias is not null && baseUrl is not null && profile is not null && auth is not null && writeAuthValid)
            {
                descriptors[i] = new ShardDescriptor(id, alias, baseUrl, linkBaseAliases.AsReadOnly(), profile, auth, writeAuth, i);
            }
        }

        registry = found.Count == 0 && profilesByName is not null ? new ShardRegistry(descriptors) : null;
        errors = found.AsReadOnly();
        return registry is not null;
    }

    /// <summary>
    /// Validates one configured shard's <see cref="ShardOptions.WriteAuth"/> against its <see cref="ShardOptions.Auth"/>
    /// (vNext V1) from configuration alone: it parses, and names a different principal from the read credential. Needs no
    /// backend profile and acquires no credential, so a host with writes enabled can refuse a bad pair at startup, before any
    /// registry is built.
    /// </summary>
    /// <param name="shard">The configured shard.</param>
    /// <param name="configurationIndex">
    /// The shard's key under <c>Federation:Shards</c> as configured: a non-negative decimal index, which may be sparse and is
    /// reported in its configured spelling (<c>5</c>, <c>01</c>), never the shard's position in a bound list.
    /// </param>
    /// <returns>Every problem, each prefixed with its configuration path; empty when there is no write credential or it is valid. Auth values are never echoed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shard"/> or <paramref name="configurationIndex"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="configurationIndex"/> is not a non-negative decimal index; it is not echoed.</exception>
    public static IReadOnlyList<string> ValidateWriteAuth(ShardOptions shard, string configurationIndex)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentNullException.ThrowIfNull(configurationIndex);
        if (!ConfigurationIndex.TryParse(configurationIndex, out _))
        {
            throw new ArgumentException("The configuration index must be a non-negative decimal index.", nameof(configurationIndex));
        }

        var found = new List<string>();
        if (shard.WriteAuth is { } writeOptions)
        {
            string path = $"{ShardsPath}:{configurationIndex}";
            _ = ParseWriteAuth(writeOptions, ShardAuth.Parse(shard.Auth, $"{path}:Auth", found), path, found);
        }

        return found.AsReadOnly();
    }

    /// <summary>
    /// Checks one shard's write credential against a given read credential: the one a read transport actually uses, which
    /// may have been captured separately from <paramref name="shard"/> (for example before a configuration reload). Each
    /// problem is reported as <see cref="ValidateWriteAuth(ShardOptions, string)"/> reports it.
    /// </summary>
    /// <param name="shard">The configured shard.</param>
    /// <param name="configurationIndex">The shard's key under <c>Federation:Shards</c>, as for <see cref="ValidateWriteAuth(ShardOptions, string)"/>.</param>
    /// <param name="readAuth">The read credential to compare with.</param>
    /// <returns>Every problem, each prefixed with its configuration path; empty when there is no write credential or it is valid. Auth values are never echoed.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="configurationIndex"/> is not a non-negative decimal index; it is not echoed.</exception>
    public static IReadOnlyList<string> ValidateWriteAuth(ShardOptions shard, string configurationIndex, ShardAuth readAuth)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentNullException.ThrowIfNull(configurationIndex);
        ArgumentNullException.ThrowIfNull(readAuth);
        if (!ConfigurationIndex.TryParse(configurationIndex, out _))
        {
            throw new ArgumentException("The configuration index must be a non-negative decimal index.", nameof(configurationIndex));
        }

        var found = new List<string>();
        if (shard.WriteAuth is { } writeOptions)
        {
            _ = ParseWriteAuth(writeOptions, readAuth, $"{ShardsPath}:{configurationIndex}", found);
        }

        return found.AsReadOnly();
    }

    /// <summary>Validates configured shards and builds a registry with writes disabled: every <see cref="ShardOptions.WriteAuth"/> is ignored.</summary>
    /// <param name="shards">The configured shards, in ordinal order. Copied.</param>
    /// <param name="profiles">The backend profiles a shard may name, with unique names.</param>
    /// <returns>The registry.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shards"/> or <paramref name="profiles"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The configuration is invalid (the message lists every error), or <paramref name="profiles"/> holds a
    /// <see langword="null"/> or a repeated name.
    /// </exception>
    public static ShardRegistry Create(IEnumerable<ShardOptions> shards, IEnumerable<BackendProfile> profiles) =>
        Create(shards, profiles, writesEnabled: false);

    /// <summary>Validates configured shards and builds a registry, reading write credentials only when <paramref name="writesEnabled"/>.</summary>
    /// <param name="shards">The configured shards, in ordinal order. Copied.</param>
    /// <param name="profiles">The backend profiles a shard may name, with unique names.</param>
    /// <param name="writesEnabled">
    /// Whether writes are enabled; see <see cref="TryCreate(IEnumerable{ShardOptions}, IEnumerable{BackendProfile}, bool, out ShardRegistry?, out IReadOnlyList{string})"/>.
    /// </param>
    /// <returns>The registry.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shards"/> or <paramref name="profiles"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The configuration is invalid (the message lists every error), or <paramref name="profiles"/> holds a
    /// <see langword="null"/> or a repeated name.
    /// </exception>
    public static ShardRegistry Create(IEnumerable<ShardOptions> shards, IEnumerable<BackendProfile> profiles, bool writesEnabled)
    {
        return TryCreate(shards, profiles, writesEnabled, out ShardRegistry? registry, out IReadOnlyList<string> errors)
            ? registry
            : throw new ArgumentException(
                $"Invalid shard configuration:{Environment.NewLine}{string.Join(Environment.NewLine, errors)}",
                nameof(shards));
    }

    // The mutation identity: parsed exactly like Auth, and a separate principal from it.
    private static (ShardAuth? WriteAuth, bool Valid) ParseWriteAuth(AuthOptions writeOptions, ShardAuth? auth, string path, List<string> found)
    {
        int before = found.Count;
        ShardAuth? writeAuth = ShardAuth.Parse(writeOptions, $"{path}:WriteAuth", found);
        if (writeAuth is not null && auth is not null && writeAuth.NamesSamePrincipalAs(auth))
        {
            found.Add($"{path}:WriteAuth: must name a different principal from Auth.");
        }

        return (writeAuth, found.Count == before);
    }

    /// <summary>
    /// Whether <paramref name="other"/> describes the same shards and reads each as the same principal: an equal
    /// <see cref="Version"/> (id, alias, canonical base URL and link aliases, profile and ordinal), and, because the version
    /// leaves <c>Auth</c> out, each shard's read credential reading as the same principal as the other's at the same ordinal:
    /// the same managed identity, or, for client credentials, the same client id in the same tenant (a multitenant app has a
    /// separate principal in each). This is stricter than the write separation rule, so a mismatch fails closed. Write
    /// credentials are not compared.
    /// </summary>
    /// <param name="other">The registry to compare with.</param>
    /// <returns><see langword="true"/> when both hold.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="other"/> is <see langword="null"/>.</exception>
    public bool HasSameShardsAndReadPrincipalsAs(ShardRegistry other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(Version, other.Version, StringComparison.Ordinal)
            && Shards.Zip(other.Shards).All(pair => pair.First.Auth.ReadsAsSamePrincipalAs(pair.Second.Auth));
    }

    /// <summary>Finds a shard by its identifier (ordinal, case-sensitive).</summary>
    /// <param name="id">The shard identifier.</param>
    /// <param name="shard">The shard, when found.</param>
    /// <returns><see langword="true"/> when the registry holds the shard.</returns>
    public bool TryGetById(ShardId id, [NotNullWhen(true)] out ShardDescriptor? shard) => _byId.TryGetValue(id, out shard);

    /// <summary>Finds a shard by its alias.</summary>
    /// <param name="alias">The shard alias.</param>
    /// <param name="shard">The shard, when found.</param>
    /// <returns><see langword="true"/> when the registry holds the shard.</returns>
    public bool TryGetByAlias(ShardAlias alias, [NotNullWhen(true)] out ShardDescriptor? shard) => _byAlias.TryGetValue(alias, out shard);

    /// <summary>
    /// Computes the version of a subset of shards, for continuation tokens that touch only some shards: the
    /// <see cref="Version"/> encoding over the participating shards in ordinal order, keeping their original ordinals.
    /// A change to a shard outside the subset does not change it.
    /// </summary>
    /// <param name="participating">The participating shards; order and repeats do not matter.</param>
    /// <returns>64 lowercase hex characters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="participating"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="participating"/> holds a <see langword="null"/> or an unknown shard.</exception>
    public string ComputeVersion(IEnumerable<ShardId> participating)
    {
        ArgumentNullException.ThrowIfNull(participating);

        var ids = new HashSet<ShardId>();
        foreach (ShardId id in participating)
        {
            if (id is null || !_byId.ContainsKey(id))
            {
                throw new ArgumentException("Every participating shard must be in the registry.", nameof(participating));
            }

            ids.Add(id);
        }

        return Digest([.. Shards.Where(s => ids.Contains(s.Id))]);
    }

    /// <summary>
    /// Builds the full URL of a resource: <c>{canonical base URL}/{type}/{id}</c> by concatenation, so an id such as
    /// <c>..</c> or a base path is kept verbatim. The same type and id on two shards give two URLs.
    /// </summary>
    /// <param name="key">The resource key.</param>
    /// <returns>The full URL.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The key's shard is not in the registry.</exception>
    [SuppressMessage(
        "Design",
        "CA1055:URI-like return values should not be strings",
        Justification = "A Uri would re-normalise '.' and '..' ids; the full URL is the exact concatenated text.")]
    public string FullUrl(ResourceKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return _byId.TryGetValue(key.Shard, out ShardDescriptor? shard)
            ? $"{shard.CanonicalBaseUrl}/{key.Type.Value}/{key.Id.Value}"
            : throw new ArgumentException("The key's shard is not in the registry.", nameof(key));
    }

    private static Dictionary<string, BackendProfile> IndexProfiles(IEnumerable<BackendProfile> profiles)
    {
        var byName = new Dictionary<string, BackendProfile>(StringComparer.Ordinal);
        foreach (BackendProfile profile in profiles)
        {
            if (profile is null || !byName.TryAdd(profile.Name, profile))
            {
                throw new ArgumentException("Backend profiles must be non-null with unique names.", nameof(profiles));
            }
        }

        return byName;
    }

    private static T? ParseUnique<T>(
        string? value,
        TryParseFunc<T> tryParse,
        Func<string?, string?> validate,
        Dictionary<T, int> seen,
        int shard,
        string field,
        List<string> errors)
        where T : class
    {
        string path = $"{ShardsPath}:{shard}:{field}";
        if (!tryParse(value, out T? parsed))
        {
            errors.Add($"{path}: {validate(value)}");
            return null;
        }

        if (!seen.TryAdd(parsed, shard))
        {
            errors.Add($"{path}: duplicates {ShardsPath}:{seen[parsed]}:{field}.");
            return null;
        }

        return parsed;
    }

    /// <summary>
    /// Canonicalises a base form and claims it for <paramref name="shard"/>. A form may not equal any claimed form, and
    /// may not be nested (on a segment boundary) over or under another shard's form.
    /// </summary>
    private static string? ClaimBase(string? value, int shard, string path, List<ClaimedBase> claimed, List<string> errors)
    {
        if (ShardBaseUrl.Canonicalize(value, out string canonical) is { } error)
        {
            errors.Add($"{path}: {error}");
            return null;
        }

        foreach (ClaimedBase other in claimed)
        {
            if (string.Equals(canonical, other.Canonical, StringComparison.Ordinal))
            {
                errors.Add($"{path}: duplicates {other.Path}.");
                return null;
            }

            if (shard != other.Shard
                && (canonical.StartsWith(other.Canonical + "/", StringComparison.Ordinal)
                    || other.Canonical.StartsWith(canonical + "/", StringComparison.Ordinal)))
            {
                errors.Add($"{path}: must not be nested over or under {other.Path} of another shard.");
                return null;
            }
        }

        claimed.Add(new ClaimedBase(canonical, shard, path));
        return canonical;
    }

    private static string Digest(ShardDescriptor[] shards)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("IFR1"u8);
        AppendUInt32(hash, shards.Length);
        foreach (ShardDescriptor shard in shards)
        {
            AppendString(hash, shard.Id.Value);
            AppendString(hash, shard.Alias.Value);
            AppendString(hash, shard.CanonicalBaseUrl);
            AppendUInt32(hash, shard.CanonicalLinkBaseAliases.Count);
            foreach (string linkBaseAlias in shard.CanonicalLinkBaseAliases.Order(StringComparer.Ordinal))
            {
                AppendString(hash, linkBaseAlias);
            }

            AppendString(hash, shard.Profile.Name);
            AppendUInt32(hash, shard.Ordinal);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void AppendUInt32(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, checked((uint)value));
        hash.AppendData(bytes);
    }

    private static void AppendString(IncrementalHash hash, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        AppendUInt32(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    private delegate bool TryParseFunc<T>(string? value, [NotNullWhen(true)] out T? result);

    private readonly record struct ClaimedBase(string Canonical, int Shard, string Path);
}
