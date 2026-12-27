using System.Globalization;
using System.Text.RegularExpressions;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Writes;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The host's one immutable copy of the <c>Federation</c> settings, captured once on first use, and the startup check of
/// its policy rules that need no backend profile: the release, limits, deadlines, tokens and chain resolution
/// (<see cref="FederationOptionsValidator.ValidatePolicy"/>), and the shape of every setting.
/// </summary>
/// <remarks>
/// The copy is taken when it is first resolved, after the builder's own checks (such as the Redis continuation section),
/// which may be before the host starts (the request pipeline resolves it); the check at start does not rely on that: it
/// reads the security settings and the limits the builder captured again when the host starts, in one settled read, and
/// compares them with what was captured (<see cref="AddStartupCheck"/>).
/// With writes off, the write-only settings are recorded only as present and never read (<see cref="ReadSecurity"/>).
/// <see cref="IConfiguration"/> has no atomic snapshot, so a copy (the section, including its own value) is accepted only
/// when two consecutive reads are equal (with writes off in both, ignoring the write-only settings) and no reload was
/// signalled from before the first read until after the second; otherwise it is read again, at most
/// <see cref="SettleAttempts"/> times, and then startup fails. That detects a reload signalled during the capture. It does
/// not detect a provider that changes its data repeatedly without signalling, in step with both reads (or one whose change
/// lands between swapping its data and signalling): equality is the only guard there. The security rules do not depend
/// on the copy being one generation (see below). Every check, including the section's own shape, is derived from the
/// accepted copy without reading live configuration again. Startup validates it, and the search state builds every publication from it, so a configuration reload between the two
/// cannot make them disagree. The write switch and grants and every write credential check (vNext V1,
/// <see cref="WriteSettings"/>) are read from the same copy. With writes off, the write-only settings are removed before its
/// shape check and binding, as v1 ignored them: <c>Writes</c> is dropped, and each shard's <c>WriteAuth</c> becomes unset
/// while its row stays present, so no write-only shape can affect the read path and a row that held only <c>WriteAuth</c>
/// is reported as v1 reports a row with no settings it knows. The separation rules are checked against the values each
/// path actually uses, never against two parts of this copy, so they hold even if the copy mixed generations: the write
/// roles (from this copy, as write admission uses them) against the read grants read admission actually registered
/// (<see cref="SearchHostSettings"/>, captured when the host was built), so no role can read and write. Each write credential is checked here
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

    // The subtrees the security capture covers, by their first key segment, relative to the Federation section.
    private static readonly string[] CoveredSubtrees = ["Host", nameof(FederationOptions.Writes), nameof(FederationOptions.Shards)];

    /// <summary>The failure when the section did not settle.</summary>
    internal static readonly string Unsettled =
        $"{FederationOptions.SectionName}: the settings changed while they were being read and did not settle after {SettleAttempts} attempts.";

    /// <summary>The failure for a setting the host builder captured that the copy taken at start no longer agrees with.</summary>
    /// <param name="path">The setting's configuration path.</param>
    /// <returns>The path-only failure.</returns>
    internal static string ChangedDuringStartup(string path) => $"{path} changed during startup; restart the host once its configuration is stable.";

    /// <summary>
    /// Takes the one security capture: <c>Federation:Host</c>, <c>Federation:Writes:Enabled</c> and every
    /// <c>Federation:Shards</c> row, read with the copy's own reader (the layering rule at every grant and credential node) until two reads agree
    /// with no reload signalled between them. Caller authentication, the read grants, the catalog transport and the copy are
    /// all built from it, and nothing reads those settings from configuration again except the copy's check at start.
    /// </summary>
    /// <param name="configuration">The live configuration, while the host is built.</param>
    /// <returns>The capture.</returns>
    /// <exception cref="InvalidOperationException">The settings kept changing (<see cref="Unsettled"/>); no value is echoed.</exception>
    internal static ConfigurationCapture CaptureSecurity(IConfiguration configuration)
    {
        // Only the covered settings are read and settled here: every other setting is read lazily, at start. Within each
        // read, Host and the write switch come first; the shard rows are read only when that read shows a read host, so
        // the decision and the capture come from the same reads, inside one reload-token window.
        if (ReadSettled(configuration, ReadSecurity) is not var (_, snapshot))
        {
            throw new InvalidOperationException(Unsettled);
        }

        return new ConfigurationCapture(snapshot.Select(setting => KeyValuePair.Create($"{FederationOptions.SectionName}:{setting.Key}", setting.Value)));
    }

    /// <summary>
    /// One read of the security settings, as everything built from them uses them; the capture, the copy and both checks
    /// at start read through it, so they compare the same effective state. The write switch is read first. With writes
    /// off, <c>Host:WriteRoles</c> and each shard's <c>WriteAuth</c> are unused, so each is recorded only as present (a
    /// section or row holding only it keeps its shape) and nothing in it is read. <c>Host</c> is read next; when it shows
    /// no read host nothing under it is used, so the read is the switch alone and the shard rows are not read.
    /// </summary>
    private static (string? SectionValue, KeyValuePair<string, string?>[] Settings) ReadSecurity(IConfiguration configuration)
    {
        // Each setting is read once per read, so a value that changes on every read cannot pair up with itself.
        KeyValuePair<string, string?>[] writeSwitch = PrimarySearchState.Snapshot(
            configuration, key => IsCovered(key) && IsFirst(key, nameof(FederationOptions.Writes)), withSectionValue: false).Settings;
        bool writesOff = WritesReadOff(writeSwitch);
        KeyValuePair<string, string?>[] host = PrimarySearchState.Snapshot(
            configuration, key => IsFirst(key, "Host"), writesOff ? key => IsAt(key, "Host", WriteSettings.WriteRolesKey) : null, withSectionValue: false).Settings;
        var read = new ConfigurationCapture(host.Select(setting => KeyValuePair.Create($"{FederationOptions.SectionName}:{setting.Key}", setting.Value)));
        if (!SearchHostSettings.IsReadHost(read.Configuration))
        {
            return (null, writeSwitch);
        }

        KeyValuePair<string, string?>[] shards = PrimarySearchState.Snapshot(
            configuration, IsShards, writesOff ? key => IsAt(key, nameof(FederationOptions.Shards), null, nameof(ShardOptions.WriteAuth)) : null, withSectionValue: false).Settings;
        return (null, [.. writeSwitch, .. host, .. shards]);
    }

    /// <summary>
    /// One read of the whole section for the copy: the security settings through <see cref="ReadSecurity"/>, then every
    /// other setting. With writes off, nothing under <c>Writes</c> beyond the switch is read either; the copy drops it.
    /// </summary>
    private static (string? SectionValue, KeyValuePair<string, string?>[] Settings) ReadFederation(IConfiguration configuration)
    {
        KeyValuePair<string, string?>[] security = ReadSecurity(configuration).Settings;
        bool writesOff = WritesReadOff(security);
        (string? sectionValue, KeyValuePair<string, string?>[] rest) = PrimarySearchState.Snapshot(configuration, Rest);
        return (sectionValue, [.. security, .. rest.Where(setting => !IsCovered(setting.Key))]);

        // Neither Host nor Shards nor the switch, all read above. Writes itself is visited only to reach its other settings,
        // and with writes off not at all.
        bool Rest(string key) => IsFirst(key, nameof(FederationOptions.Writes))
            ? !writesOff && !IsAt(key, nameof(FederationOptions.Writes), nameof(WriteOptions.Enabled))
            : !IsFirst(key, "Host") && !IsShards(key);
    }

    private static bool IsShards(string key) => IsFirst(key, nameof(FederationOptions.Shards));

    private static bool IsFirst(string key, string name) =>
        string.Equals(key.Split(ConfigurationPath.KeyDelimiter, 2)[0], name, StringComparison.OrdinalIgnoreCase);

    // Whether the key is exactly the given segments; a null segment matches any key.
    private static bool IsAt(string key, params string?[] names)
    {
        string[] segments = key.Split(ConfigurationPath.KeyDelimiter);
        return segments.Length == names.Length
            && segments.Zip(names).All(pair => pair.Second is null || string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Registers, for a host with no read host, the capture's own check at start. Such a host uses only two captured
    /// settings: whether there is a read host (there is not, so search is off) and <c>Writes:Enabled</c> (which must be
    /// off); the shard rows are unused, since search, the transport and writes all need a read host. They are read again
    /// with the capture's reader, which reads a host section that makes no read host as nothing, and a difference from the
    /// capture (a read host or the write switch supplied later, say) fails startup with <see cref="ChangedDuringStartup"/>.
    /// Search is not enabled.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="security">The capture taken while the host was built.</param>
    public static void AddCaptureCheck(IServiceCollection services, ConfigurationCapture security)
    {
        services.AddSingleton<IValidateOptions<CaptureCheck>>(services => new CaptureValidator(services.GetRequiredService<IConfiguration>(), security));
        // The shard rows are left to the host that uses them; this check never reads them.
        services.AddOptions<CaptureCheck>().ValidateOnStart();
    }

    /// <summary>
    /// Reads the covered settings again with the capture's reader (<see cref="ReadSecurity"/>) and compares the given
    /// subtrees with the capture: the check at start.
    /// </summary>
    private static ValidateOptionsResult CheckCapture(IConfiguration configuration, ConfigurationCapture security, string[] subtrees)
    {
        if (ReadSettled(configuration, ReadSecurity) is not var (_, current))
        {
            return ValidateOptionsResult.Fail(Unsettled);
        }

        string[] changed = ChangedSinceCapture(security, current, out _, subtrees);
        return changed.Length == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(changed);
    }

    /// <summary>The covered subtrees that changed since the capture, as path-only failures; empty when none did.</summary>
    /// <param name="security">The capture.</param>
    /// <param name="current">The later read.</param>
    /// <param name="captured">The capture's settings, relative to the section.</param>
    /// <param name="subtrees">The subtrees to compare; all covered subtrees by default.</param>
    private static string[] ChangedSinceCapture(
        ConfigurationCapture security, KeyValuePair<string, string?>[] current, out KeyValuePair<string, string?>[] captured, string[]? subtrees = null)
    {
        captured = [.. security.Settings.Select(setting => KeyValuePair.Create(setting.Key[(FederationOptions.SectionName.Length + 1)..], setting.Value))];
        return [.. ChangedSubtrees(captured, Covered(current), subtrees ?? CoveredSubtrees)
            .Select(subtree => ChangedDuringStartup($"{FederationOptions.SectionName}:{subtree}"))];
    }

    /// <summary>
    /// Registers the one copy and the check to run when the host starts. The copy may be resolved before the host starts
    /// (the request pipeline resolves it), so the check does not rely on the comparison the copy made when it was taken:
    /// when the host starts, before any hosted service (the server included) starts, it takes a fresh copy, which compares the
    /// covered settings with the capture and the transport and Redis limits with what the builder read.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="host">The read host settings read admission uses, built from <paramref name="security"/>.</param>
    /// <param name="security">The security capture (<see cref="CaptureSecurity"/>); the copy takes those settings from it.</param>
    public static void AddStartupCheck(IServiceCollection services, SearchHostSettings host, ConfigurationCapture security)
    {
        // Each capture is an instance registered while the host was built, except the read transport's registry, which is
        // resolved only once the write settings hold, with writes on or off.
        services.AddSingleton(services => new BuilderCaptures(
            host,
            services.GetService<ShardRegistry>,
            services.GetService<ShardTransportCapture>(),
            services.GetService<StockRedisContinuations.InlineLimitCapture>(),
            security,
            // A container may implement the registration report itself without resolving it as a service.
            (services as IServiceProviderIsService ?? services.GetService<IServiceProviderIsService>())?.IsService(typeof(ShardRegistry))));
        services.AddSingleton(services => Capture(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<BuilderCaptures>()));
        services.AddSingleton<IValidateOptions<StartupCheck>>(services => new Validator(
            services.GetRequiredService<FederationPolicy>(), services.GetRequiredService<IConfiguration>(), services.GetRequiredService<BuilderCaptures>()));
        services.AddOptions<StartupCheck>().ValidateOnStart();
    }

    /// <summary>Takes the copy of the live configuration and checks it.</summary>
    /// <param name="configuration">The live configuration.</param>
    /// <param name="built">
    /// What the host builder captured, which the copy must agree with. A registered read transport's registry is resolved,
    /// with writes on or off, only once the write settings hold, and must describe the copy's shards and read principals.
    /// </param>
    internal static FederationPolicy Capture(IConfiguration configuration, BuilderCaptures built)
    {
        if (ReadSettled(configuration, ReadFederation) is not var (sectionValue, snapshot))
        {
            return new FederationPolicy([], [Unsettled], WriteSettings.Disabled);
        }

        // The security settings come from the builder's capture, not this read. This read of them, with the same reader, is
        // the one check that they did not change in between; any difference fails startup, naming only the subtree.
        if (built.Security is { } security)
        {
            if (ChangedSinceCapture(security, snapshot, out KeyValuePair<string, string?>[] captured) is { Length: > 0 } changedSubtrees)
            {
                return new FederationPolicy(snapshot, changedSubtrees, WriteSettings.Disabled);
            }

            snapshot = [.. snapshot.Where(setting => !IsCovered(setting.Key)), .. captured];
        }

        // Nothing below reads the live configuration: every check is derived from this one copy.
        if (PrimarySearchState.CheckSectionShape(sectionValue, snapshot) is { } section)
        {
            return new FederationPolicy(snapshot, [section], WriteSettings.Disabled);
        }

        // The write settings and every read credential are checked as written in this same copy, before anything binds it.
        var writeFailures = new List<string>();
        var credentialFailures = new List<string>();
        var changed = new List<string>();
        WriteSettings writes;
        using (var copy = new ConfigurationManager())
        {
            copy.AddInMemoryCollection(snapshot.Select(setting => KeyValuePair.Create($"{FederationOptions.SectionName}:{setting.Key}", setting.Value)));
            // Two keys naming one index (0 and 00) would both bind, as two shards; with writes on or off, nothing binds the
            // list, checks a row or resolves a registry until the raw keys are distinct. A key that is not an index is the
            // shape check's (above) to refuse.
            if (RepeatsAShardIndex(copy))
            {
                return new FederationPolicy(snapshot, [RepeatedShardIndex], WriteSettings.Disabled);
            }

            // The raw read credentials first: nothing binds a shard, or compares it with the transport, until they hold.
            CheckReadCredentials(copy, credentialFailures);
            writes = WriteSettings.Read(copy, snapshot, built.ReadRoles, credentialFailures.Count == 0, writeFailures);
        }

        if (credentialFailures.Count > 0)
        {
            // Binding would report the same fields again, as invalid values or not at all; each problem is reported once.
            return new FederationPolicy(snapshot, [.. writeFailures, .. credentialFailures], WriteSettings.Disabled);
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

        // The policy's own checks and the captured limits come before the registry is resolved, so a factory can neither mask
        // them nor do work first. The transport and the stock Redis continuations consume what the builder read; the copy
        // must hold the same values.
        string[] policyFailures = ConfiguredPaths(FederationOptionsValidator.ValidatePolicy(options), settings);
        string[] limitChanges = [.. ChangedLimits(options, built).Select(ChangedDuringStartup)];

        // A registered read transport, with writes on or off, must read the copy's shards as the copy's principals: code that
        // registers its own transport controls its own credentials, but the gateway refuses one that differs. It is resolved
        // only once the write settings, the policy and every shard check that needs no profile hold, so nothing it does can
        // mask their path-only failures.
        // A container that cannot say whether one is registered is not taken to have none, nor to have one: only the shard
        // rows that are configured are checked first (an empty list is wrong only beside a transport), then the provider is
        // asked, and only a registry it returns is compared. A known registry also needs configured shards.
        if (writeFailures.Count == 0 && built.ReadTransportRegistered is not false)
        {
            IReadOnlyList<string> shardFailures = built.ReadTransportRegistered is null && options.Shards.Count == 0
                ? []
                : ShardRegistry.CheckWithoutProfiles(options.Shards, writes.Enabled);
            if (shardFailures.Count > 0)
            {
                string[] rowFailures = ConfiguredPaths(shardFailures, settings);
                changed.AddRange(built.ReadTransportRegistered is null ? rowFailures.Select(CheckedWithoutRegistrations) : rowFailures);
            }
            else if (policyFailures.Length == 0
                && limitChanges.Length == 0
                && built.ReadTransport() is { } readTransport
                && !WriteSettings.DescribesReadTransport(options.Shards, readTransport))
            {
                changed.Add(WriteSettings.TransportMismatch);
            }
        }

        string[] failures = [.. writeFailures, .. policyFailures, .. changed, .. limitChanges];
        return new FederationPolicy(settings, failures, failures.Length == 0 ? writes : WriteSettings.Disabled);
    }

    /// <summary>The failure for shard keys that name one index twice (<c>0</c> and <c>00</c>); no key is echoed.</summary>
    internal const string RepeatedShardIndex = $"{FederationOptions.SectionName}:{nameof(FederationOptions.Shards)}: must not repeat an index.";

    private static bool RepeatsAShardIndex(ConfigurationManager copy)
    {
        var seen = new HashSet<int>();
        return copy.GetSection($"{FederationOptions.SectionName}:{nameof(FederationOptions.Shards)}").GetChildren()
            .Any(row => ConfigurationIndex.TryParse(row.Key, out int index) && !seen.Add(index));
    }

    // A host on such a container may register no read transport, so its rows' failures say why they were checked at all.
    private static string CheckedWithoutRegistrations(string failure) =>
        $"{failure.TrimEnd('.')} (checked at startup because the service container cannot report whether a read transport is registered).";

    private const string BackendCallPath = $"{FederationOptions.SectionName}:{nameof(FederationOptions.Timeouts)}:{nameof(TimeoutOptions.BackendCall)}";
    private const string MaxResponseBytesPath = $"{FederationOptions.SectionName}:{nameof(FederationOptions.Limits)}:{nameof(LimitOptions.MaxResponseBytes)}";
    private const string InlineLimitPath = $"{FederationOptions.SectionName}:{nameof(FederationOptions.Tokens)}:{nameof(TokenOptions.MaxInlineTokenBytes)}";

    /// <summary>The paths of the limits the builder captured whose value in <paramref name="options"/> differs.</summary>
    private static IEnumerable<string> ChangedLimits(FederationOptions options, BuilderCaptures built)
    {
        if (built.Transport is { } transport && transport.BackendCall != options.Timeouts.BackendCall)
        {
            yield return BackendCallPath;
        }

        if (built.Transport is { } capture && capture.MaxResponseBytes != options.Limits.MaxResponseBytes)
        {
            yield return MaxResponseBytesPath;
        }

        if (built.InlineLimit is { } inline && inline.Bytes != options.Tokens.MaxInlineTokenBytes)
        {
            yield return InlineLimitPath;
        }
    }

    /// <summary>
    /// The check at start: the security settings against the capture, and the limits the builder captured (the transport's
    /// call deadline and response limit, the stock Redis inline limit) against what it read. Both are read inside one
    /// reload-token window and settled together, so a reload signalled while either is read retries both, and one that
    /// never settles fails startup (<see cref="Unsettled"/>). Only the captured limits are read; a value that no longer
    /// binds counts as changed. Nothing else is compared here: the host serves the copy it validated.
    /// </summary>
    private static string[] CheckAtStart(IConfiguration configuration, BuilderCaptures built)
    {
        (string Key, string Path)[] limits = [.. CapturedLimits(built)];
        if (built.Security is null && limits.Length == 0)
        {
            return [];
        }

        if (ReadSettled(configuration, read => ReadAtStart(read, built.Security is not null, limits)) is not var (_, current))
        {
            return [Unsettled];
        }

        var changed = new List<string>();
        if (built.Security is { } security)
        {
            changed.AddRange(ChangedSinceCapture(security, current, out _, CoveredSubtrees));
        }

        // Each captured limit is bound from its own subtree alone (the key and everything under it, so a limit that became
        // an object is refused by the shape check rather than its children being dropped and the default bound). A parent's
        // own value (a provider can report "" for one) belongs to the copy's checks, not this one. A limit that no longer
        // binds has changed.
        foreach ((string key, string path) in limits)
        {
            KeyValuePair<string, string?>[] subtree = [.. current.Where(setting => IsAtOrUnder(setting.Key, key))];
            try
            {
                if (ChangedLimits(PrimarySearchState.Bind(subtree), built).Contains(path, StringComparer.Ordinal))
                {
                    changed.Add(ChangedDuringStartup(path));
                }
            }
            catch (InvalidOperationException)
            {
                changed.Add(ChangedDuringStartup(path));
            }
        }

        return [.. changed];
    }

    // One read at start: the covered settings with the capture's reader, then the captured limits, everything under them and
    // their parents, relative to the section. No other setting is read.
    private static (string? SectionValue, KeyValuePair<string, string?>[] Settings) ReadAtStart(
        IConfiguration configuration, bool security, (string Key, string Path)[] limits)
    {
        KeyValuePair<string, string?>[] covered = security ? ReadSecurity(configuration).Settings : [];
        KeyValuePair<string, string?>[] captured = limits.Length == 0
            ? []
            : PrimarySearchState.Snapshot(configuration, IsCapturedLimitOrParent, withSectionValue: false).Settings;
        return (null, [.. covered, .. captured]);

        bool IsCapturedLimitOrParent(string key) =>
            limits.Any(limit => IsAtOrUnder(key, limit.Key) || limit.Key.StartsWith(key + ConfigurationPath.KeyDelimiter, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsAtOrUnder(string key, string limit) =>
        key.Equals(limit, StringComparison.OrdinalIgnoreCase)
        || key.StartsWith(limit + ConfigurationPath.KeyDelimiter, StringComparison.OrdinalIgnoreCase);

    private static readonly string[] LimitKeys = ["Timeouts:BackendCall", "Limits:MaxResponseBytes", "Tokens:MaxInlineTokenBytes"];

    // The captured limits, each as its key relative to the section and its full path.
    private static IEnumerable<(string Key, string Path)> CapturedLimits(BuilderCaptures built) =>
        [
            .. built.Transport is null ? [] : new[] { (LimitKeys[0], BackendCallPath), (LimitKeys[1], MaxResponseBytesPath) },
            .. built.InlineLimit is null ? [] : new[] { (LimitKeys[2], InlineLimitPath) },
        ];

    // Host and Shards entirely; of Writes, only the switch (and Writes itself, when it is a value), not other settings under it.
    private static bool IsCovered(string key)
    {
        string[] segments = key.Split(ConfigurationPath.KeyDelimiter);
        return Is(segments[0], "Host") || Is(segments[0], nameof(FederationOptions.Shards))
            || (Is(segments[0], nameof(FederationOptions.Writes)) && (segments.Length == 1 || Is(segments[1], nameof(WriteOptions.Enabled))));

        static bool Is(string segment, string name) => string.Equals(segment, name, StringComparison.OrdinalIgnoreCase);
    }

    private static KeyValuePair<string, string?>[] Covered(IEnumerable<KeyValuePair<string, string?>> settings) =>
        [.. settings.Where(setting => IsCovered(setting.Key))];

    /// <summary>
    /// The covered subtrees whose settings differ between the capture and a later read. When writes are off in either, the
    /// write-only settings are left out of <c>Host</c> and <c>Shards</c> (<see cref="ReadOnlyProjection"/>): a read with
    /// writes off records them only as present, and a change of the switch is reported as itself. The switch counts
    /// unless it is off in both.
    /// </summary>
    private static string[] ChangedSubtrees(KeyValuePair<string, string?>[] captured, KeyValuePair<string, string?>[] current, string[] subtrees)
    {
        bool capturedOff = WritesReadOff(captured);
        bool currentOff = WritesReadOff(current);
        KeyValuePair<string, string?>[] before = capturedOff || currentOff ? ReadOnlyProjection(captured) : captured;
        KeyValuePair<string, string?>[] after = capturedOff || currentOff ? ReadOnlyProjection(current) : current;
        return [.. subtrees.Where(subtree => subtree == nameof(FederationOptions.Writes)
                ? !(capturedOff && currentOff) && !Ordered(captured, subtree).SequenceEqual(Ordered(current, subtree), SettingComparer.Instance)
                : !Ordered(before, subtree).SequenceEqual(Ordered(after, subtree), SettingComparer.Instance))
            .Select(subtree => subtree == nameof(FederationOptions.Writes) ? $"{subtree}:{nameof(WriteOptions.Enabled)}" : subtree)];

        static IEnumerable<KeyValuePair<string, string?>> Ordered(KeyValuePair<string, string?>[] settings, string subtree) =>
            settings.Where(setting => string.Equals(setting.Key.Split(ConfigurationPath.KeyDelimiter, 2)[0], subtree, StringComparison.OrdinalIgnoreCase))
                .OrderBy(setting => setting.Key, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks every shard's <c>Auth</c> as written (<see cref="ShardCredentialSettings"/>), whether or not writes are on.
    /// A row whose key is not a decimal index is left to the shape check, which refuses it without echoing the key.
    /// </summary>
    private static void CheckReadCredentials(ConfigurationManager copy, List<string> failures)
    {
        string shards = $"{FederationOptions.SectionName}:{nameof(FederationOptions.Shards)}";
        foreach (IConfigurationSection row in copy.GetSection(shards).GetChildren().Where(row => ConfigurationIndex.TryParse(row.Key, out _)))
        {
            _ = ShardCredentialSettings.Check(row, nameof(ShardOptions.Auth), $"{shards}:{row.Key}:{nameof(ShardOptions.Auth)}", "credential", failures);
        }
    }

    /// <summary>
    /// Reads twice per attempt with <paramref name="read"/>, at most <see cref="SettleAttempts"/> attempts, and accepts the second
    /// read only when the two are the same effective configuration and the configuration's reload token, taken before the
    /// first read, has not fired by the end of the second. Equality alone is not enough: reloads that alternate between
    /// field reads can make two walks equal while each holds a combination that never existed. When the write switch reads
    /// off in both reads, they are compared as a read-only host sees them (<see cref="ReadOnlyProjection"/>), so a change
    /// only to settings it ignores is no change; a change to the switch itself always is. The copy returned is the read
    /// itself, not the projection.
    /// </summary>
    /// <returns>The accepted copy, or <see langword="null"/> when no attempt was accepted.</returns>
    private static (string? SectionValue, KeyValuePair<string, string?>[] Settings)? ReadSettled(
        IConfiguration configuration, Func<IConfiguration, (string? SectionValue, KeyValuePair<string, string?>[] Settings)> read)
    {
        for (int attempt = 0; attempt < SettleAttempts; attempt++)
        {
            IChangeToken reload = configuration.GetReloadToken();
            (string? SectionValue, KeyValuePair<string, string?>[] Settings) first = read(configuration);
            (string? SectionValue, KeyValuePair<string, string?>[] Settings) second = read(configuration);
            bool readOnly = WritesReadOff(first.Settings) && WritesReadOff(second.Settings);
            bool equal = string.Equals(first.SectionValue, second.SectionValue, StringComparison.Ordinal)
                && (readOnly ? ReadOnlyProjection(first.Settings) : first.Settings).AsSpan()
                    .SequenceEqual(readOnly ? ReadOnlyProjection(second.Settings) : second.Settings, SettingComparer.Instance);
            if (equal && !reload.HasChanged)
            {
                return second;
            }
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

    /// <summary>The options type whose validation is the capture check of a host with no read host; it carries nothing.</summary>
    internal sealed class CaptureCheck;

    private sealed class CaptureValidator(IConfiguration configuration, ConfigurationCapture security) : IValidateOptions<CaptureCheck>
    {
        // The two subtrees a host with no read host uses; the shard rows are not compared.
        private static readonly string[] Used = ["Host", nameof(FederationOptions.Writes)];

        public ValidateOptionsResult Validate(string? name, CaptureCheck options) => CheckCapture(configuration, security, Used);
    }

    // The copy's own failures, then, read again now at start however early the copy was resolved and inside one reload-token
    // window, the security settings against the capture and the transport and Redis limits against what the builder read.
    private sealed class Validator(FederationPolicy policy, IConfiguration configuration, BuilderCaptures built) : IValidateOptions<StartupCheck>
    {
        public ValidateOptionsResult Validate(string? name, StartupCheck options)
        {
            if (policy.Failures.Count > 0)
            {
                return ValidateOptionsResult.Fail(policy.Failures);
            }

            string[] changed = CheckAtStart(configuration, built);
            return changed.Length == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(changed);
        }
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
