using System.Globalization;
using System.Text.RegularExpressions;
using Ignixa.Federation.Api.Writes;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Microsoft.Extensions.Options;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The host's one immutable copy of the <c>Federation</c> settings, captured once on first use, and the startup check of
/// its policy rules that need no backend profile: the release, limits, deadlines, tokens and chain resolution
/// (<see cref="FederationOptionsValidator.ValidatePolicy"/>), and the shape of every setting.
/// </summary>
/// <remarks>
/// The copy is taken when it is first resolved, after the builder's own checks (such as the Redis continuation section).
/// It is one generation of the section, including the section's own value: a provider can swap its data in the middle of
/// a walk before it signals the reload, so the section is read in full until two consecutive reads agree (at most
/// <see cref="SettleAttempts"/> comparisons; otherwise startup fails; with writes off in both, ignoring the write-only
/// settings), and every check, including the section's own shape,
/// is derived from that copy without reading live configuration again. Startup validates it, and the search state builds every publication from it, so a configuration reload between the two
/// cannot make them disagree. The write switch and grants and every write credential check (vNext V1,
/// <see cref="WriteSettings"/>) are read from the same copy. With writes off, the write-only settings are removed before its
/// shape check and binding, as v1 ignored them: <c>Writes</c> is dropped, and each shard's <c>WriteAuth</c> becomes unset
/// while its row stays present, so no write-only shape can affect the read path and a row that held only <c>WriteAuth</c>
/// is reported as v1 reports a row with no settings it knows. The write roles are compared with the read grants read
/// admission actually registered (<see cref="SearchHostSettings"/>, captured when the host was built), not with this later
/// copy, so a reload between the two captures cannot let a role read and write. Each write credential is checked here
/// against the copy's <c>Auth</c> and, when a read transport is registered (catalog mode), against the <c>Auth</c> that
/// transport was built with, so the transport never sends a request, not even an admission probe, as a write identity.
/// The authoritative check is against the read credential of every view before it is installed
/// (<see cref="PrimarySearch.Create"/>), because the registry version leaves <c>Auth</c> out. The search state checks it before it resolves a seed view, so an invalid setting fails
/// before any seed factory, capability view, admission or shard call. Each failure names its configuration path and never
/// a configured value.
/// </remarks>
internal sealed partial class FederationPolicy
{
    private FederationPolicy(KeyValuePair<string, string?>[] settings, IReadOnlyList<string> failures, WriteSettings writes)
    {
        Settings = settings;
        Failures = failures;
        Writes = writes;
    }

    /// <summary>Gets the <c>Federation</c> settings, relative to the section, including explicit <see langword="null"/> leaves.</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> Settings { get; }

    /// <summary>Gets the failures found in the settings; empty when they are valid.</summary>
    public IReadOnlyList<string> Failures { get; }

    /// <summary>Gets the write switch and grants; <see cref="WriteSettings.Disabled"/> when writes are off or the copy is invalid.</summary>
    public WriteSettings Writes { get; }

    /// <summary>The most consecutive full reads compared before a section that keeps changing fails startup.</summary>
    internal const int SettleAttempts = 3;

    /// <summary>The failure when the section did not settle.</summary>
    internal static readonly string Unsettled =
        $"{FederationOptions.SectionName}: the settings changed while they were being read and did not settle after {SettleAttempts} attempts.";

    /// <summary>Registers the one copy and the check to run when the host starts.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="host">The read host settings read admission uses; the write roles are compared with its grants.</param>
    public static void AddStartupCheck(IServiceCollection services, SearchHostSettings host)
    {
        services.AddSingleton(services => Capture(
            services.GetRequiredService<IConfiguration>(), host.RoleGrants.Keys, services.GetService<ShardRegistry>));
        services.AddSingleton<IValidateOptions<StartupCheck>, Validator>();
        services.AddOptions<StartupCheck>().ValidateOnStart();
    }

    /// <summary>Takes the copy of the live configuration and checks it.</summary>
    /// <param name="configuration">The live configuration.</param>
    /// <param name="readRoles">The roles read admission grants; no write role may be one of them.</param>
    /// <param name="readTransport">
    /// Resolves the registry the read transport was built from, or <see langword="null"/> when the host registers none; each
    /// write credential must name a different principal from its shard's read credential there. Called only when the
    /// captured write switch is valid and on, so with writes off no registry is resolved at startup, as in v1.
    /// </param>
    internal static FederationPolicy Capture(IConfiguration configuration, IEnumerable<string> readRoles, Func<ShardRegistry?> readTransport)
    {
        if (ReadSettled(configuration) is not var (sectionValue, snapshot))
        {
            return new FederationPolicy([], [Unsettled], WriteSettings.Disabled);
        }

        // Nothing below reads the live configuration: every check is derived from this one copy.
        if (PrimarySearchState.CheckSectionShape(sectionValue, snapshot) is { } section)
        {
            return new FederationPolicy(snapshot, [section], WriteSettings.Disabled);
        }

        // The write settings are read from this same copy, before anything binds it.
        var writeFailures = new List<string>();
        WriteSettings writes;
        using (var copy = new ConfigurationManager())
        {
            copy.AddInMemoryCollection(snapshot.Select(setting => KeyValuePair.Create($"{FederationOptions.SectionName}:{setting.Key}", setting.Value)));
            writes = WriteSettings.Read(copy, snapshot, readRoles, readTransport, writeFailures);
        }

        KeyValuePair<string, string?>[] settings = writes.Enabled ? snapshot : WithoutWriteSettings(snapshot);

        FederationOptions options;
        try
        {
            options = PrimarySearchState.Bind(settings);
        }
        catch (InvalidOperationException malformed)
        {
            // Bind's message names only the settings' paths, one per line.
            return new FederationPolicy(settings, [.. writeFailures, .. malformed.Message.Split(Environment.NewLine)], WriteSettings.Disabled);
        }

        string[] failures = [.. writeFailures, .. ConfiguredPaths(FederationOptionsValidator.ValidatePolicy(options), settings)];
        return new FederationPolicy(settings, failures, failures.Length == 0 ? writes : WriteSettings.Disabled);
    }

    /// <summary>
    /// Reads the whole section until two consecutive reads are the same effective configuration, comparing at most
    /// <see cref="SettleAttempts"/> pairs. The reload token alone cannot detect a change under a walk: a provider swaps its
    /// data before raising it. When the write switch reads off in both reads, they are compared as a read-only host sees
    /// them (<see cref="ReadOnlyProjection"/>), so a change only to settings it ignores cannot stop it starting; a change to
    /// the switch itself is always a change. The copy returned is the read itself, not the projection.
    /// </summary>
    /// <returns>The settled copy, or <see langword="null"/> when the section kept changing.</returns>
    private static (string? SectionValue, KeyValuePair<string, string?>[] Settings)? ReadSettled(IConfiguration configuration)
    {
        (string? SectionValue, KeyValuePair<string, string?>[] Settings) previous = PrimarySearchState.Snapshot(configuration);
        for (int attempt = 0; attempt < SettleAttempts; attempt++)
        {
            (string? SectionValue, KeyValuePair<string, string?>[] Settings) current = PrimarySearchState.Snapshot(configuration);
            bool readOnly = WritesReadOff(previous.Settings) && WritesReadOff(current.Settings);
            if (string.Equals(previous.SectionValue, current.SectionValue, StringComparison.Ordinal)
                && (readOnly ? ReadOnlyProjection(previous.Settings) : previous.Settings).AsSpan()
                    .SequenceEqual(readOnly ? ReadOnlyProjection(current.Settings) : current.Settings, SettingComparer.Instance))
            {
                return current;
            }

            previous = current;
        }

        return null;
    }

    /// <summary>
    /// The settings a read-only host acts on, for the settle comparison only: all of <c>Writes</c>,
    /// <c>Host:WriteRoles</c> and every shard's <c>WriteAuth</c> are dropped. A shard row whose only settings were
    /// <c>WriteAuth</c> keeps one <see langword="null"/> marker, because v1 still sees that row (and refuses it); a row
    /// with any other setting is present either way, so adding or removing its <c>WriteAuth</c> is no change.
    /// </summary>
    private static KeyValuePair<string, string?>[] ReadOnlyProjection(KeyValuePair<string, string?>[] settings)
    {
        var kept = new List<KeyValuePair<string, string?>>();
        var writeOnlyRows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var readRows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string?> setting in settings)
        {
            string[] segments = setting.Key.Split(ConfigurationPath.KeyDelimiter, 4);
            if (Is(segments, 0, nameof(FederationOptions.Writes))
                || (Is(segments, 0, ConfigurationPath.GetSectionKey(SearchHostSettings.SectionName)) && Is(segments, 1, WriteSettings.WriteRolesKey)))
            {
                continue;
            }

            bool shardSetting = Is(segments, 0, nameof(FederationOptions.Shards)) && segments.Length >= 3;
            if (shardSetting && Is(segments, 2, nameof(ShardOptions.WriteAuth)))
            {
                writeOnlyRows.TryAdd(segments[1], ConfigurationPath.Combine(segments[0], segments[1], segments[2]));
                continue;
            }

            if (shardSetting)
            {
                readRows.Add(segments[1]);
            }

            kept.Add(setting);
        }

        kept.AddRange(writeOnlyRows.Where(row => !readRows.Contains(row.Key)).Select(row => KeyValuePair.Create(row.Value, (string?)null)));
        return [.. kept];

        static bool Is(string[] segments, int index, string name) =>
            segments.Length > index && string.Equals(segments[index], name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the write switch in <paramref name="settings"/> is valid and off, as the policy reads it.</summary>
    private static bool WritesReadOff(KeyValuePair<string, string?>[] settings)
    {
        using var copy = new ConfigurationManager();
        copy.AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create($"{FederationOptions.SectionName}:{setting.Key}", setting.Value)));
        return WriteSettings.TryReadEnabled(copy, out bool enabled, out _) && !enabled;
    }

    /// <summary>
    /// Maps every <c>Federation</c> path in <paramref name="failures"/> to the configured keys. Validators name a collection
    /// entry by its position in the bound list, which compacts sparse configured indexes (<c>Passthrough:5</c> alone binds
    /// as element 0); each position becomes the configured numeric key at that position, in the binder's order. The shape
    /// check has already refused any non-numeric key under a collection, so no other key can be echoed.
    /// </summary>
    /// <param name="failures">Failures from validating options bound from <paramref name="settings"/>.</param>
    /// <param name="settings">The settings the options were bound from, relative to the section.</param>
    /// <returns>The failures, naming configured paths.</returns>
    internal static string[] ConfiguredPaths(IEnumerable<string> failures, IEnumerable<KeyValuePair<string, string?>> settings)
    {
        using var snapshot = new ConfigurationManager();
        snapshot.AddInMemoryCollection(settings);
        return [.. failures.Select(failure => FederationPath().Replace(failure, match => ConfiguredPath(match.Value, snapshot)))];
    }

    private static string ConfiguredPath(string path, IConfiguration snapshot)
    {
        string[] segments = path.Split(':');
        IConfiguration node = snapshot;
        for (int i = 1; i < segments.Length; i++)
        {
            if (ConfigurationIndex.TryParse(segments[i], out int position))
            {
                IConfigurationSection[] entries = [.. node.GetChildren()];
                if (position >= entries.Length)
                {
                    return path;
                }

                node = entries[position];
                segments[i] = entries[position].Key;
            }
            else
            {
                node = node.GetSection(segments[i]);
            }
        }

        return string.Join(':', segments);
    }

    // The copy without its write-only settings, for a host with writes off, as v1 saw them: a setting v1 did not know was
    // ignored, but its parent stayed. Writes and everything under it is dropped; it is a top-level option, so nothing else
    // depends on its presence. Each shard's WriteAuth subtree is replaced by one explicit null WriteAuth, which the shape
    // check treats as unset and binding ignores, so a row whose only child was WriteAuth stays present as a row with no
    // settings and its missing read settings are reported exactly as v1 reports a row with only an unknown child. Keys
    // match case-insensitively, as configuration keys do, and keep their configured spelling.
    private static KeyValuePair<string, string?>[] WithoutWriteSettings(IEnumerable<KeyValuePair<string, string?>> settings)
    {
        var kept = new List<KeyValuePair<string, string?>>();
        var rows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string?> setting in settings)
        {
            string[] segments = setting.Key.Split(ConfigurationPath.KeyDelimiter, 4);
            if (string.Equals(segments[0], nameof(FederationOptions.Writes), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (segments.Length >= 3
                && string.Equals(segments[0], nameof(FederationOptions.Shards), StringComparison.OrdinalIgnoreCase)
                && string.Equals(segments[2], nameof(ShardOptions.WriteAuth), StringComparison.OrdinalIgnoreCase))
            {
                string writeAuth = ConfigurationPath.Combine(segments[0], segments[1], segments[2]);
                rows.TryAdd(writeAuth, writeAuth);
                continue;
            }

            kept.Add(setting);
        }

        kept.AddRange(rows.Values.Select(writeAuth => KeyValuePair.Create(writeAuth, (string?)null)));
        return [.. kept];
    }

    [GeneratedRegex(@"\bFederation(?::[A-Za-z0-9_]+)+", RegexOptions.CultureInvariant)]
    private static partial Regex FederationPath();

    /// <summary>Fails exactly as the startup check does when the copy is invalid.</summary>
    /// <exception cref="OptionsValidationException">The copy is invalid.</exception>
    public void ThrowIfInvalid()
    {
        if (Failures.Count > 0)
        {
            throw new OptionsValidationException(Options.DefaultName, typeof(StartupCheck), Failures);
        }
    }

    /// <summary>The options type whose validation is the startup check; it carries nothing.</summary>
    internal sealed class StartupCheck;

    private sealed class Validator(FederationPolicy policy) : IValidateOptions<StartupCheck>
    {
        public ValidateOptionsResult Validate(string? name, StartupCheck options) =>
            policy.Failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(policy.Failures);
    }

    /// <summary>Compares settings by key and value, ordinally: a copy is the same generation only if every byte agrees.</summary>
    private sealed class SettingComparer : IEqualityComparer<KeyValuePair<string, string?>>
    {
        public static SettingComparer Instance { get; } = new();

        public bool Equals(KeyValuePair<string, string?> x, KeyValuePair<string, string?> y) =>
            string.Equals(x.Key, y.Key, StringComparison.Ordinal) && string.Equals(x.Value, y.Value, StringComparison.Ordinal);

        public int GetHashCode(KeyValuePair<string, string?> obj) =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(obj.Key), obj.Value is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.Value));
    }
}
