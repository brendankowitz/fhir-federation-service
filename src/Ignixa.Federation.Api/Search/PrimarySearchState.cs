using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Ignixa.Federation.Api.Metadata;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Shards.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// Whether a configured host has a capabilities view yet, and everything built from it, as one immutable bundle.
/// Also the <c>search-capabilities</c> readiness check: unhealthy while there is no view.
/// </summary>
/// <remarks>
/// A host with no <see cref="SearchCapabilities"/> is up but cold: every route that needs the view refuses before doing any
/// work. The view is the one registered at startup, built eagerly so a missing transport, invalid options or a registry
/// mismatch still fail startup, and afterwards whatever a trusted component publishes through
/// <see cref="IFederationCapabilityPublisher"/>; the latest publication is the only source, and a withdrawal does not fall
/// back to the registered view. The search and the capability statement are built from that one view, as a pair, before
/// they are installed, so they cannot describe different views and a failed build installs nothing. A request reads
/// <see cref="Current"/> once and uses only that bundle, so a publication never changes a request in flight.
/// <para>
/// Capture the raw search options at startup so publication cannot mix newly reloaded settings with the host's startup
/// settings: that copy is the <see cref="FederationPolicy"/>, the same one the host start validates. A malformed value or a
/// policy rule failure fails the host start, and fails <see cref="Create"/> before the seed view is resolved; the shard
/// rules need a view's profiles, so they are checked when a view is prepared.
/// </para>
/// Readers do not take the writer lock. Manual <see cref="Publish"/> serializes its build and swap and uses unconditional
/// currency. A proof-backed source prepares outside its commit gate and owns the order of its installs and withdrawals.
/// </remarks>
internal sealed partial class PrimarySearchState : IHealthCheck, IFederationCapabilityPublisher
{
    /// <summary>The name of the readiness check.</summary>
    public const string HealthCheckName = "search-capabilities";

    /// <summary>The fixed diagnostics every cold refusal carries.</summary>
    public const string NotReady = "Federation capabilities are not ready.";

    private readonly IServiceProvider _services;
    private readonly IFederationSearchSpecification _specification;
    private readonly SearchHostSettings _settings;
    private readonly IReadOnlyList<KeyValuePair<string, string?>> _federation;
    private readonly Lock _writer = new();
    private Ready? _current;

    private PrimarySearchState(IServiceProvider services, SearchHostSettings settings)
    {
        _services = services;
        _specification = services.GetRequiredService<IFederationSearchSpecification>();
        _settings = settings;
        _federation = services.GetRequiredService<FederationPolicy>().Settings;
    }

    /// <summary>
    /// Gets the installed bundle if its evidence still holds, or <see langword="null"/> while the host has none or the evidence
    /// has turned false.
    /// </summary>
    /// <remarks>
    /// Reads the generation once and evaluates its <see cref="Ready.IsCurrent"/> once, so a caller must capture the result once
    /// per request and not re-evaluate it in flight. The predicate must be trusted, thread-safe, synchronous, non-throwing and
    /// free of I/O. A reader never clears the state; an invalid generation stays installed until replaced or withdrawn.
    /// </remarks>
    public Ready? Current => Volatile.Read(ref _current) is { } ready && ready.IsCurrent() ? ready : null;

    /// <summary>
    /// Builds a complete, coherent search and capability statement from <paramref name="capabilities"/> with the startup
    /// settings, without installing it, taking the writer lock or evaluating <paramref name="isCurrent"/>.
    /// </summary>
    /// <param name="capabilities">The view to build from.</param>
    /// <param name="isCurrent">The evidence that the view is still the one to serve; see <see cref="Current"/> for its contract.</param>
    /// <param name="readableTypes">
    /// The types with proven owner-qualified reads, or <see langword="null"/> for a static or manual view, whose searchable
    /// types are all readable. The read serves only searchable types in this set, frozen into the bundle.
    /// </param>
    /// <returns>The prepared bundle; <see cref="Install"/> makes it visible.</returns>
    /// <exception cref="InvalidOperationException">Search cannot be built (see <see cref="PrimarySearch.Create"/>); nothing is installed.</exception>
    internal Ready Prepare(SearchCapabilities capabilities, Func<bool> isCurrent, IReadOnlySet<ResourceType>? readableTypes = null)
    {
        if (!ReferenceEquals(capabilities.Specification, _specification))
        {
            throw new InvalidOperationException("The capabilities must use the host's federation search specification.");
        }

        // Bound per build from the startup copy. Startup already checked the policy rules (AddPrimarySearch); the shard
        // rules need the view's profiles, so they are checked here.
        FederationOptions options = Bind(_federation);
        PrimarySearch search = PrimarySearch.Create(_services, _settings, options, capabilities, readableTypes);
        DateTimeOffset publishedAt = _services.GetRequiredService<TimeProvider>().GetUtcNow();
        byte[] statement = MetadataEndpoints.WriteStatement(
            _settings.PublicBase, publishedAt, capabilities.Resources, search.Reads, search.ExecutesReverseIncludes, _specification);
        return new Ready(search, statement, isCurrent);
    }

    /// <summary>
    /// One full read of the <c>Federation</c> section: its own value and its settings, relative to the section, as an
    /// immutable copy. A leaf keeps an explicit <see langword="null"/> (such as a JSON <c>null</c>), so <see cref="Bind"/>
    /// can tell it from an omitted setting. A grant or credential section overridden by a higher-priority source is read as
    /// that override (<see cref="ConfigurationLayers"/>). One read is not proof of one generation; see
    /// <see cref="FederationPolicy"/>.
    /// </summary>
    /// <param name="configuration">The configuration.</param>
    /// <param name="include">
    /// Which settings to read, by key relative to the section; a node it refuses is neither read nor descended into.
    /// <see langword="null"/> reads every setting.
    /// </param>
    /// <param name="presenceOnly">
    /// Which included settings to record by presence alone, by key relative to the section: such a node is recorded as an
    /// explicit <see langword="null"/>, and neither its value nor anything under it is read. <see langword="null"/> records none.
    /// </param>
    /// <param name="withSectionValue">
    /// Whether to read the section's own value; when not, it is returned as <see langword="null"/>, so a read made of several
    /// snapshots reads it once.
    /// </param>
    internal static (string? SectionValue, KeyValuePair<string, string?>[] Settings) Snapshot(
        IConfiguration configuration, Func<string, bool>? include = null, Func<string, bool>? presenceOnly = null, bool withSectionValue = true)
    {
        IConfigurationSection federation = configuration.GetSection(FederationOptions.SectionName);
        string? sectionValue = withSectionValue ? federation.Value : null;
        int prefix = federation.Path.Length + 1;
        var settings = new List<KeyValuePair<string, string?>>();
        var pending = new Stack<IConfigurationSection>(federation.GetChildren());
        while (pending.TryPop(out IConfigurationSection? section))
        {
            if (include is not null && !include(section.Path[prefix..]))
            {
                continue;
            }

            if (presenceOnly is not null && presenceOnly(section.Path[prefix..]))
            {
                settings.Add(new(section.Path[prefix..], null));
                continue;
            }

            // A node at or under a grant or credential section that a higher-priority source clears reads as the clear alone,
            // at any depth, so the copy and its shape checks agree that none of the cleared children is in force
            // (ConfigurationLayers).
            bool layered = IsUnderGrantOrCredential(section.Path);
            if (layered && ConfigurationLayers.OverridesInheritedChildren(configuration, section.Path, out string? overriding))
            {
                settings.Add(new(section.Path[prefix..], overriding));
                continue;
            }

            // Under a grant or credential, the node's own value is its highest source's, as a nested root's explicit null
            // would otherwise read as a lower value (ConfigurationLayers.OwnValue).
            string? value = layered ? ConfigurationLayers.OwnValue(configuration, section.Path, section.Value) : section.Value;
            bool leaf = true;
            foreach (IConfigurationSection child in section.GetChildren())
            {
                leaf = false;
                pending.Push(child);
            }

            if (leaf || value is not null)
            {
                settings.Add(new(section.Path[prefix..], value));
            }
        }

        return (sectionValue, [.. settings]);
    }

    // The nodes the layering rule covers: at or under the read and write grants, and each shard's read and write credential.
    // A shard row whose key is not a decimal index is left to the shard-list check, which refuses it without echoing the key:
    // the layering diagnostics name their path, which would carry the key's text.
    private static bool IsUnderGrantOrCredential(string path)
    {
        string[] segments = path.Split(ConfigurationPath.KeyDelimiter);
        return (segments.Length >= 3 && Is(segments[0], FederationOptions.SectionName) && Is(segments[1], "Host")
                && (Is(segments[2], "Roles") || Is(segments[2], "WriteRoles")))
            || (segments.Length >= 4 && Is(segments[0], FederationOptions.SectionName) && Is(segments[1], nameof(FederationOptions.Shards))
                && ConfigurationIndex.TryParse(segments[2], out _)
                && (Is(segments[3], nameof(ShardOptions.Auth)) || Is(segments[3], nameof(ShardOptions.WriteAuth))));

        static bool Is(string segment, string name) => string.Equals(segment, name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Binds <see cref="FederationOptions"/> from a <see cref="Snapshot"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// A value cannot be converted, or a scalar setting is an explicit <see langword="null"/>, an object or an array. The
    /// message names only the settings' paths, one per line, never a value; there is no inner exception.
    /// </exception>
    internal static FederationOptions Bind(IEnumerable<KeyValuePair<string, string?>> federation)
    {
        var options = new FederationOptions();
        using var snapshot = new ConfigurationManager();
        snapshot.AddInMemoryCollection(federation);
        var shapes = new List<string>();
        CheckScalarShapes(snapshot.GetChildren(), typeof(FederationOptions), shapes);
        if (shapes.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, shapes));
        }

        try
        {
            snapshot.Bind(options);
        }
        catch (InvalidOperationException malformed)
        {
            // The binder quotes the value before the path ("...value '<value>' at '<path>' to type '<type>'."), and its inner
            // exception quotes it too. Only the path, matched at the end of the message, is kept.
            Match path = BinderPath().Match(malformed.Message);
            throw new InvalidOperationException(path.Success
                ? Invalid(path.Groups["path"].Value)
                : $"{FederationOptions.SectionName}: a setting is not a valid value.");
        }

        return options;
    }

    // The binder silently skips a setting of the wrong shape, leaving the default to be validated in its place, so every
    // shape is checked against the option's kind. The JSON provider reads null and {} as a null value, and "" and [] as "".
    //   Non-nullable scalar (number, switch, duration, enum): only a non-empty value.
    //   String: any value, or unset; never children.
    //   Options object (also the Federation section): unset or named children; never a non-empty value, never indexes,
    //   and "" only alongside named children (a provider such as the command line can report "" for a parent key; alone,
    //   "" is an empty array or string that binds nothing).
    //   Collection: unset, "" (an empty array) or indexed children; never a non-empty value, never named children (which
    //   are reported at the collection's path, without the key).
    //   Collection element: as its kind, except that it must be present (null and {} are refused).
    // FederationOptions has no dictionary. Unknown named children are ignored, as the binder ignores them.
    private static void CheckScalarShapes(IEnumerable<IConfigurationSection> sections, Type type, List<string> failures)
    {
        foreach (IConfigurationSection section in sections)
        {
            if (type.GetProperty(section.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.PropertyType
                is not { } member)
            {
                continue;
            }

            CheckShape(section, member, element: false, failures);
        }
    }

    /// <summary>
    /// Reports the <c>Federation</c> section itself written as a value or an array, which binds nothing, judged from a
    /// <see cref="Snapshot"/>: the section's own value and the first key segment of each setting, its children.
    /// </summary>
    internal static string? CheckSectionShape(string? sectionValue, IEnumerable<KeyValuePair<string, string?>> settings)
    {
        string[] children = [.. settings.Select(setting => setting.Key.Split(ConfigurationPath.KeyDelimiter)[0]).Distinct(StringComparer.OrdinalIgnoreCase)];
        return IsMisshapenObject(sectionValue, children)
            ? $"{FederationOptions.SectionName}: is not a valid value."
            : null;
    }

    private static void CheckShape(IConfigurationSection section, Type member, bool element, List<string> failures)
    {
        IConfigurationSection[] children = [.. section.GetChildren()];
        if (IsScalar(member))
        {
            bool valueType = member.IsValueType;
            bool nullable = !valueType || Nullable.GetUnderlyingType(member) is not null;
            if (children.Length > 0 || (section.Value is null && (element || !nullable)) || (section.Value is "" && valueType))
            {
                failures.Add(Invalid(section.Path));
            }

            return;
        }

        if (member != typeof(string) && member.GetInterfaces().Append(member).FirstOrDefault(IsEnumerable) is { } enumerable)
        {
            if (!string.IsNullOrEmpty(section.Value))
            {
                failures.Add(Invalid(section.Path));
                return;
            }

            // A named key is reported at the collection, never by name: the key itself is not a setting the binder knows.
            if (children.Any(child => !IsIndex(child)))
            {
                failures.Add(Invalid(section.Path));
                return;
            }

            Type item = enumerable.GetGenericArguments()[0];
            foreach (IConfigurationSection child in children)
            {
                CheckShape(child, item, element: true, failures);
            }

            return;
        }

        if (IsMisshapenObject(section.Value, children) || (element && children.Length == 0))
        {
            failures.Add(Invalid(section.Path));
            return;
        }

        CheckScalarShapes(children, member, failures);
    }

    private static bool IsMisshapenObject(string? value, IConfigurationSection[] children) =>
        IsMisshapenObject(value, [.. children.Select(child => child.Key)]);

    private static bool IsMisshapenObject(string? value, string[] childKeys) =>
        !string.IsNullOrEmpty(value) || childKeys.Any(key => ConfigurationIndex.TryParse(key, out _)) || (value is not null && childKeys.Length == 0);

    private static bool IsIndex(IConfigurationSection section) =>
        ConfigurationIndex.TryParse(section.Key, out _);

    private static bool IsEnumerable(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>);

    private static bool IsScalar(Type type)
    {
        Type underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying.IsPrimitive || underlying.IsEnum || underlying == typeof(string) || underlying == typeof(decimal)
            || underlying == typeof(TimeSpan) || underlying == typeof(DateTimeOffset) || underlying == typeof(DateTime)
            || underlying == typeof(Guid) || underlying == typeof(Uri);
    }

    private static string Invalid(string path) => $"{FederationOptions.SectionName}:{path}: is not a valid value.";

    [GeneratedRegex(@"' at '(?<path>[A-Za-z0-9_:]+)' to type '[^']*'\.\z", RegexOptions.CultureInvariant)]
    private static partial Regex BinderPath();

    /// <summary>Swaps in a bundle prepared by this state, without building, blocking or checking evidence.</summary>
    /// <remarks>
    /// The sole proof-backed publisher must call this under its evidence commit gate, ordered with its own
    /// <c>Publish(null)</c> withdrawals. Do not run an independent manual publisher on that host.
    /// </remarks>
    internal void Install(Ready prepared) => Volatile.Write(ref _current, prepared);

    /// <summary>Builds the state, seeded from the registered view if there is one.</summary>
    /// <param name="services">The application services.</param>
    /// <param name="settings">The validated host settings.</param>
    /// <returns>The state, cold when no view is registered.</returns>
    /// <exception cref="Microsoft.Extensions.Options.OptionsValidationException">The <see cref="FederationPolicy"/> is invalid; no seed is resolved.</exception>
    /// <exception cref="InvalidOperationException">A view is registered but search cannot be built (see <see cref="PrimarySearch.Create"/>).</exception>
    public static PrimarySearchState Create(IServiceProvider services, SearchHostSettings settings)
    {
        // Checked before the seed is resolved, so an invalid setting never runs a seed factory.
        services.GetRequiredService<FederationPolicy>().ThrowIfInvalid();
        var state = new PrimarySearchState(services, settings);
        state.Publish(services.GetService<SearchCapabilities>());
        return state;
    }

    /// <summary>Builds a cold state that never looks at a registered view; the proof-backed worker is its only publisher.</summary>
    /// <param name="services">The application services.</param>
    /// <param name="settings">The validated host settings.</param>
    /// <returns>The cold state.</returns>
    public static PrimarySearchState CreateCold(IServiceProvider services, SearchHostSettings settings) => new(services, settings);

    /// <inheritdoc />
    public void Publish(SearchCapabilities? capabilities)
    {
        // A withdrawal must wait for an in-progress build so the build cannot install after the withdrawal returns.
        lock (_writer)
        {
            Volatile.Write(ref _current, capabilities is null ? null : Prepare(capabilities, static () => true));
        }
    }

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(Current is not null ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy(NotReady));

    /// <summary>What a view makes available: the search and the capability statement bytes written from the same view.</summary>
    /// <param name="Search">The search planned against the view.</param>
    /// <param name="Statement">The serialized CapabilityStatement.</param>
    /// <param name="IsCurrent">The evidence predicate, evaluated by <see cref="Current"/>.</param>
    internal sealed record Ready(PrimarySearch Search, ReadOnlyMemory<byte> Statement, Func<bool> IsCurrent);
}
