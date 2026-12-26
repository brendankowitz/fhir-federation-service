using System.Globalization;
using Ignixa.Federation.Api.Authorization;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Configuration;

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

    /// <summary>
    /// The failure when the configured shards are not the ones a registered read transport was built with. The stock
    /// catalog transport is built from the same security capture as the copy, so it cannot differ: a later shard change is
    /// reported as <c>Federation:Shards changed during startup</c>. Only a registry the host supplied itself, built from
    /// other settings, can fail this way.
    /// </summary>
    internal const string TransportMismatch =
        "Federation:Shards does not match the shards of the registered read transport, which was built from other settings.";

    private const string ShardsPath = $"{FederationOptions.SectionName}:{nameof(FederationOptions.Shards)}";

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
    /// copy's shards must be that registry's shards, read as the same principals, for the same reason. It is called at most
    /// once, and only when the switch is valid and on and every raw read and write credential, and the shard list itself,
    /// passed its check: with writes off nothing is resolved, as in v1, and a factory that throws or reads the settings
    /// itself can never replace a credential's path-only failure.
    /// </param>
    /// <param name="readCredentialsValid">
    /// Whether every shard's raw <c>Auth</c> passed its check. When it did not, the shards are neither bound nor compared
    /// with the read transport, so the caller's credential failure is the only one reported for it.
    /// </param>
    /// <param name="failures">Receives each path-only failure.</param>
    /// <returns>The settings; <see cref="Disabled"/> when writes are off or any write setting is invalid.</returns>
    public static WriteSettings Read(
        IConfiguration configuration,
        IReadOnlyList<KeyValuePair<string, string?>> settings,
        IEnumerable<string> readRoles,
        Func<ShardRegistry?> readTransport,
        bool readCredentialsValid,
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
        // Present and valid (RoleGrantSettings), and at least one role: absent writes would be refused for every writer.
        if (!RoleGrantSettings.TryRead(configuration.GetSection(HostPath), WriteRolesKey, out Dictionary<string, IReadOnlyCollection<ResourceType>>? grants)
            || grants is null)
        {
            failures.Add($"{HostPath}:{WriteRolesKey} is missing or invalid.");
        }
        else if (readRoles.Any(grants.ContainsKey))
        {
            // Independent roles: a role that read and wrote would let a read grant write.
            failures.Add($"{HostPath}:{WriteRolesKey} must not name a role that {HostPath}:Roles also names.");
        }

        ValidateCredentials(configuration, settings, readTransport, readCredentialsValid, failures);
        return failures.Count == before ? new WriteSettings(true, grants!.AsReadOnly()) : Disabled;
    }

    /// <summary>
    /// Checks every configured write credential from configuration alone, without acquiring one. The raw shape comes first,
    /// because binding silently drops what is not usable: a <c>WriteAuth</c> that is a scalar, an explicit JSON <c>null</c>
    /// or an empty object would leave the shard looking as if it had none, and a dropped or blank field would turn a
    /// user-assigned managed identity into the host's system-assigned one. Then each pair, on the bound list, is checked as
    /// the registry checks it, and its bound position is mapped back to the configured key by
    /// <see cref="FederationPolicy.ConfiguredPaths"/>. When a read transport is registered (catalog mode), the copy's shards
    /// must first be the transport's: the same registry version and the same read principal for each shard, or startup
    /// fails with <see cref="TransportMismatch"/>. The stock catalog transport is built from the copy's own security capture,
    /// so with it this holds by construction and a later change fails as changed during startup instead; the check guards
    /// a registry the host supplied itself, built from other settings. Its admission probes run before
    /// any view is prepared, so this is what keeps them from reading as a write identity; once it holds, the copy's
    /// <c>Auth</c> is the identity the transport reads each shard as, and one comparison with it is enough. These are the
    /// early checks; the authoritative one is against the read credential of each view before it is installed
    /// (<see cref="PrimarySearch.Create"/>). The raw shape is <see cref="ShardCredentialSettings"/>'s, as for <c>Auth</c>: an unknown field is refused.
    /// </summary>
    /// <remarks>
    /// Shard keys follow the catalog reader's contract: each must be a <see cref="ConfigurationIndex"/>, and a key that is
    /// not, or repeats an index, fails as a whole-list error that never echoes the key.
    /// </remarks>
    private static void ValidateCredentials(
        IConfiguration configuration,
        IReadOnlyList<KeyValuePair<string, string?>> settings,
        Func<ShardRegistry?> readTransport,
        bool readCredentialsValid,
        List<string> failures)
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
            // The same raw rule as Auth: an object of the credential's own fields, each one non-blank value.
            _ = ShardCredentialSettings.Check(
                row, nameof(ShardOptions.WriteAuth), $"{ShardsPath}:{row.Key}:{nameof(ShardOptions.WriteAuth)}", "write credential", failures);
        }

        // Pairs are checked on the bound list, by position. A row that is not a present object is the policy's shape check
        // to refuse, and the binder might not keep its position, so pairs wait for it.
        // Nor is anything bound while a raw credential, read or write, is invalid: binding would misread it.
        if (failures.Count == before && readCredentialsValid && !badKey && !repeated && rows.Values.All(row => row.GetChildren().Any()))
        {
            var shards = new List<ShardOptions>();
            configuration.GetSection(ShardsPath).Bind(shards);
            // The copy's shards must be the transport's, read as the same principals; then the copy's Auth is the identity the
            // transport reads each shard as, and one comparison with it covers both.
            // Resolved only now, once every raw credential has passed: nothing it does can mask a path-only failure.
            if (readTransport() is { } transport && !DescribesReadTransport(shards, transport))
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
