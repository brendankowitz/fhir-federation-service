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
/// Startup validates it, and the search state builds every publication from it, so a configuration reload between the two
/// cannot make them disagree. The write switch and grants and every write credential check (vNext V1,
/// <see cref="WriteSettings"/>) are read from the same copy. With writes off, the write-only settings are removed before its
/// shape check and binding, as v1 ignored them: <c>Writes</c> is dropped, and each shard's <c>WriteAuth</c> becomes unset
/// while its row stays present, so no write-only shape can affect the read path and a row that held only <c>WriteAuth</c>
/// is reported as v1 reports a row with no settings it knows. A write setting that must differ from a read setting is
/// compared with what the read path actually uses, captured when the host was built, not with this later copy: the write
/// roles with the read grants of the registered <see cref="SearchHostSettings"/>, and each write credential with the read
/// credential of the registered read transport (<see cref="ShardRegistry"/>), so a reload between the two captures cannot
/// let a role read and write or let the read identity write. The search state checks it before it resolves a seed view, so an invalid setting fails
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
        KeyValuePair<string, string?>[] snapshot = PrimarySearchState.Snapshot(configuration);
        if (PrimarySearchState.CheckSectionShape(configuration) is { } section)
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
}
