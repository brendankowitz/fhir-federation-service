using System.Globalization;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Writes;

/// <summary>
/// The write switch and the write grants (vNext V1), read from the host's one <see cref="FederationPolicy"/> copy of the
/// <c>Federation</c> settings, with every write-only startup check.
/// </summary>
/// <remarks>
/// <para>
/// Only omitting <c>Federation:Writes:Enabled</c> leaves writes off; with writes off nothing else here is read, so a stale
/// or malformed write setting cannot affect a read-only host. With writes on, <c>Federation:Host:WriteRoles</c> must grant
/// at least one role in its documented shape, and every shard's <c>WriteAuth</c> that is present must be a complete object
/// of single non-blank values naming a principal other than the shard's <c>Auth</c>. These are the only checks that
/// report a <c>WriteAuth</c> shape: with writes off the policy copy drops <c>WriteAuth</c> before its own shape check.
/// </para>
/// <para>Every failure names a configuration path and never a configured value. Thread-safe: immutable.</para>
/// </remarks>
internal sealed class WriteSettings
{
    private const string WritesPath = "Federation:Writes";
    private const string EnabledKey = "Enabled";
    private const string HostPath = "Federation:Host";
    internal const string WriteRolesKey = "WriteRoles";

    /// <summary>The failure when the configured shards are not the ones the read transport was built with.</summary>
    internal const string TransportMismatch =
        "Federation:Shards does not match the shards the read transport was built with, for example because configuration changed during startup.";
    private const string ShardsPath = $"{FederationOptions.SectionName}:{nameof(FederationOptions.Shards)}";

    private static readonly string[] CredentialFields =
    [
        nameof(AuthOptions.Type),
        nameof(AuthOptions.Resource),
        nameof(AuthOptions.ClientId),
        nameof(AuthOptions.TenantId),
        nameof(AuthOptions.SecretName),
    ];

    private WriteSettings(bool enabled, IReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> roleGrants)
    {
        Enabled = enabled;
        RoleGrants = roleGrants;
    }

    /// <summary>Gets the settings of a host whose writes are off.</summary>
    public static WriteSettings Disabled { get; } = new(false, new Dictionary<string, IReadOnlyCollection<ResourceType>>().AsReadOnly());

    /// <summary>The switch that admits owner-qualified writes.</summary>
    public const string EnabledPath = $"{WritesPath}:{EnabledKey}";

    /// <summary>Gets a value indicating whether owner-qualified writes are admitted.</summary>
    public bool Enabled { get; }

    /// <summary>Gets each write role and the resource types it may write; independent of the read <c>Roles</c>.</summary>
    public IReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> RoleGrants { get; }

    /// <summary>
    /// Reads the switch strictly: only omitting it means off; otherwise it must be one scalar that is <c>true</c> or
    /// <c>false</c> in any letter case once surrounding white space (<see cref="string.Trim()"/>) is removed. An empty value,
    /// an explicit JSON <c>null</c>, an empty object, a section with children or a NUL-padded value is refused rather than
    /// read as off. <see cref="bool.TryParse(string, out bool)"/> is deliberately not used: it also strips NUL characters.
    /// </summary>
    /// <remarks>
    /// Presence is decided among the parent's children: a JSON <c>null</c> or <c>{}</c> is a key with neither a value nor
    /// children, which <c>Exists()</c> would report as absent.
    /// </remarks>
    /// <param name="configuration">The configuration.</param>
    /// <param name="enabled">Whether writes are on, when the switch is valid.</param>
    /// <param name="failure">The path-only failure, when it is not.</param>
    /// <returns><see langword="true"/> when the switch is absent or valid.</returns>
    public static bool TryReadEnabled(IConfiguration configuration, out bool enabled, out string? failure)
    {
        enabled = false;
        failure = null;
        IConfigurationSection? setting = configuration.GetSection(WritesPath).GetChildren()
            .FirstOrDefault(child => string.Equals(child.Key, EnabledKey, StringComparison.OrdinalIgnoreCase));
        if (setting is null)
        {
            return true;
        }

        string? value = setting.GetChildren().Any() ? null : setting.Value?.Trim();
        if (string.Equals(value, bool.TrueString, StringComparison.OrdinalIgnoreCase))
        {
            enabled = true;
            return true;
        }

        if (string.Equals(value, bool.FalseString, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        failure = $"{EnabledPath} must be true or false.";
        return false;
    }

    /// <summary>Reads the write settings from a copy of the <c>Federation</c> settings, adding every failure.</summary>
    /// <param name="configuration">The copy, as configuration (keys under <c>Federation</c>).</param>
    /// <param name="settings">The same copy as relative settings, for mapping bound positions to configured keys.</param>
    /// <param name="readRoles">
    /// The roles read admission actually grants (the registered read host's), not the copy's <c>Roles</c>: a reload between
    /// the two captures must not let a role read and write.
    /// </param>
    /// <param name="readTransport">
    /// Resolves the registry the read transport was built from, or <see langword="null"/> when none is registered. The
    /// copy's shards must be that registry's shards, read as the same principals, for the same reason. It is called once,
    /// and only when the switch is valid and on: with writes off nothing is resolved, as in v1.
    /// </param>
    /// <param name="failures">Receives each path-only failure.</param>
    /// <returns>The settings; <see cref="Disabled"/> when writes are off or any write setting is invalid.</returns>
    public static WriteSettings Read(
        IConfiguration configuration,
        IReadOnlyList<KeyValuePair<string, string?>> settings,
        IEnumerable<string> readRoles,
        Func<ShardRegistry?> readTransport,
        List<string> failures)
    {
        if (!TryReadEnabled(configuration, out bool enabled, out string? switchFailure))
        {
            failures.Add(switchFailure!);
            return Disabled;
        }

        if (!enabled)
        {
            return Disabled;
        }

        int before = failures.Count;
        Dictionary<string, IReadOnlyCollection<ResourceType>>? grants = ReadGrants(configuration.GetSection(HostPath));
        if (grants is null)
        {
            failures.Add($"{HostPath}:{WriteRolesKey} is missing or invalid.");
        }
        else if (readRoles.Any(grants.ContainsKey))
        {
            // Independent roles: a role that read and wrote would let a read grant write.
            failures.Add($"{HostPath}:{WriteRolesKey} must not name a role that {HostPath}:Roles also names.");
        }

        ValidateCredentials(configuration, settings, readTransport(), failures);
        return failures.Count == before ? new WriteSettings(true, grants!.AsReadOnly()) : Disabled;
    }

    /// <summary>
    /// Reads <c>WriteRoles</c> strictly: it must be present and an object of role names, each an array of resource types.
    /// Absence, an explicit <c>null</c>, an empty object or array, a scalar, a role whose types are not an array, a type
    /// entry that is not a single value at a <see cref="ConfigurationIndex"/>, an invalid type, or a role name of ASCII
    /// digits only (what an array of type arrays binds to; numeric role names are not supported) grants nothing.
    /// </summary>
    /// <remarks>
    /// The section and each role must have children and carry no non-empty value of their own (some providers give a parent
    /// an empty value); the JSON provider reads <c>[]</c> as an empty value and <c>null</c> or <c>{}</c> as no value.
    /// </remarks>
    /// <returns>The grants, or <see langword="null"/> when the shape or a type is invalid.</returns>
    private static Dictionary<string, IReadOnlyCollection<ResourceType>>? ReadGrants(IConfigurationSection host)
    {
        IConfigurationSection? roles = host.GetChildren()
            .FirstOrDefault(child => string.Equals(child.Key, WriteRolesKey, StringComparison.OrdinalIgnoreCase));
        if (roles is null || !IsGroup(roles))
        {
            return null;
        }

        var grants = new Dictionary<string, IReadOnlyCollection<ResourceType>>(StringComparer.Ordinal);
        foreach (IConfigurationSection role in roles.GetChildren())
        {
            if (role.Key.All(char.IsAsciiDigit) || !IsGroup(role))
            {
                return null;
            }

            var types = new List<ResourceType>();
            foreach (IConfigurationSection type in role.GetChildren())
            {
                // Each type entry is a single value at an index: one that also had nested settings would grant its value
                // and silently ignore the rest.
                if (!ConfigurationIndex.TryParse(type.Key, out _) || type.GetChildren().Any()
                    || !ResourceType.TryParse(type.Value, out ResourceType? parsed))
                {
                    return null;
                }

                types.Add(parsed);
            }

            grants.Add(role.Key, types.AsReadOnly());
        }

        return grants;
    }

    private static bool IsGroup(IConfigurationSection section) => string.IsNullOrEmpty(section.Value) && section.GetChildren().Any();

    /// <summary>
    /// Checks every configured write credential from configuration alone, without acquiring one. The raw shape comes first,
    /// because binding silently drops what is not usable: a <c>WriteAuth</c> that is a scalar, an explicit JSON <c>null</c>
    /// or an empty object would leave the shard looking as if it had none, and a dropped or blank field would turn a
    /// user-assigned managed identity into the host's system-assigned one. Then each pair, on the bound list, is checked as
    /// the registry checks it, and its bound position is mapped back to the configured key by
    /// <see cref="FederationPolicy.ConfiguredPaths"/>. When a read transport is registered (catalog mode), the copy's shards
    /// must first be the transport's: the same registry version and the same read principal for each shard, or startup
    /// fails with <see cref="TransportMismatch"/> (a reload between the two captures, say). Its admission probes run before
    /// any view is prepared, so this is what keeps them from reading as a write identity; once it holds, the copy's
    /// <c>Auth</c> is the identity the transport reads each shard as, and one comparison with it is enough. These are the
    /// early checks; the authoritative one is against the read credential of each view before it is installed
    /// (<see cref="PrimarySearch.Create"/>). Unknown fields are ignored, as for <c>Auth</c>.
    /// </summary>
    /// <remarks>
    /// Shard keys follow the catalog reader's contract: each must be a <see cref="ConfigurationIndex"/>, and a key that is
    /// not, or repeats an index, fails as a whole-list error that never echoes the key.
    /// </remarks>
    private static void ValidateCredentials(
        IConfiguration configuration, IReadOnlyList<KeyValuePair<string, string?>> settings, ShardRegistry? readTransport, List<string> failures)
    {
        var rows = new SortedDictionary<int, IConfigurationSection>();
        bool badKey = false;
        bool repeated = false;
        foreach (IConfigurationSection child in configuration.GetSection(ShardsPath).GetChildren())
        {
            if (!ConfigurationIndex.TryParse(child.Key, out int index))
            {
                badKey = true;
            }
            else if (!rows.TryAdd(index, child))
            {
                repeated = true;
            }
        }

        if (badKey)
        {
            failures.Add($"{ShardsPath}: every entry key must be a non-negative decimal index.");
        }

        if (repeated)
        {
            failures.Add($"{ShardsPath}: must not repeat an index.");
        }

        int before = failures.Count;
        foreach (IConfigurationSection row in rows.Values)
        {
            // Presence among the row's children: a null or empty object neither exists nor has a value, but was written.
            IConfigurationSection? writeAuth = row.GetChildren()
                .FirstOrDefault(child => string.Equals(child.Key, nameof(ShardOptions.WriteAuth), StringComparison.OrdinalIgnoreCase));
            if (writeAuth is null)
            {
                continue;
            }

            string path = $"{ShardsPath}:{row.Key}:{nameof(ShardOptions.WriteAuth)}";
            if (!string.IsNullOrEmpty(writeAuth.Value) || !writeAuth.GetChildren().Any())
            {
                failures.Add($"{path}: must be an object holding the write credential's settings.");
                continue;
            }

            // Only the credential's own fields, reported by their canonical names: a provider-supplied key is never echoed.
            foreach (string field in CredentialFields)
            {
                if (writeAuth.GetChildren().FirstOrDefault(child => string.Equals(child.Key, field, StringComparison.OrdinalIgnoreCase)) is { } value
                    && (value.GetChildren().Any() || string.IsNullOrWhiteSpace(value.Value)))
                {
                    failures.Add($"{path}:{field}: must be a single non-blank value; omit it to leave it unset.");
                }
            }
        }

        // Pairs are checked on the bound list, by position. A row that is not a present object is the policy's shape check
        // to refuse, and the binder might not keep its position, so pairs wait for it.
        if (failures.Count == before && !badKey && !repeated && rows.Values.All(row => row.GetChildren().Any()))
        {
            var shards = new List<ShardOptions>();
            configuration.GetSection(ShardsPath).Bind(shards);
            // The copy's shards must be the transport's, read as the same principals; then the copy's Auth is the identity the
            // transport reads each shard as, and one comparison with it covers both.
            if (readTransport is not null && !DescribesReadTransport(shards, readTransport))
            {
                failures.Add(TransportMismatch);
                return;
            }

            var pairs = new List<string>();
            for (int position = 0; position < shards.Count; position++)
            {
                pairs.AddRange(ShardRegistry.ValidateWriteAuth(shards[position], position.ToString(CultureInfo.InvariantCulture)));
            }

            failures.AddRange(FederationPolicy.ConfiguredPaths(pairs, settings));
        }
    }

    /// <summary>
    /// True when <paramref name="shards"/>, built into a registry with the transport's own profiles, has the transport's
    /// version (id, alias, canonical base URL and link aliases, profile and ordinal) and reads each shard as the same
    /// principal. Write credentials are not part of it.
    /// </summary>
    private static bool DescribesReadTransport(List<ShardOptions> shards, ShardRegistry readTransport)
    {
        BackendProfile[] profiles = [.. readTransport.Shards.Select(shard => shard.Profile).DistinctBy(profile => profile.Name)];
        return ShardRegistry.TryCreate(shards, profiles, out ShardRegistry? configured, out _)
            && configured.HasSameShardsAndReadPrincipalsAs(readTransport);
    }
}
