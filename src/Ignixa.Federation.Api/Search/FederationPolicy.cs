using System.Globalization;
using System.Text.RegularExpressions;
using Ignixa.Federation.Core.Configuration;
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
/// cannot make them disagree. The search state checks it before it resolves a seed view, so an invalid setting fails
/// before any seed factory, capability view, admission or shard call. Each failure names its configuration path and never
/// a configured value.
/// </remarks>
internal sealed partial class FederationPolicy
{
    private FederationPolicy(KeyValuePair<string, string?>[] settings, IReadOnlyList<string> failures)
    {
        Settings = settings;
        Failures = failures;
    }

    /// <summary>Gets the <c>Federation</c> settings, relative to the section, including explicit <see langword="null"/> leaves.</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> Settings { get; }

    /// <summary>Gets the failures found in the settings; empty when they are valid.</summary>
    public IReadOnlyList<string> Failures { get; }

    /// <summary>Registers the one copy and the check to run when the host starts.</summary>
    public static void AddStartupCheck(IServiceCollection services)
    {
        services.AddSingleton(services => Capture(services.GetRequiredService<IConfiguration>()));
        services.AddSingleton<IValidateOptions<StartupCheck>, Validator>();
        services.AddOptions<StartupCheck>().ValidateOnStart();
    }

    /// <summary>Takes the copy of the live configuration and checks it.</summary>
    internal static FederationPolicy Capture(IConfiguration configuration)
    {
        KeyValuePair<string, string?>[] settings = PrimarySearchState.Snapshot(configuration);
        if (PrimarySearchState.CheckSectionShape(configuration) is { } section)
        {
            return new FederationPolicy(settings, [section]);
        }

        FederationOptions options;
        try
        {
            options = PrimarySearchState.Bind(settings);
        }
        catch (InvalidOperationException malformed)
        {
            // Bind's message names only the settings' paths, one per line.
            return new FederationPolicy(settings, malformed.Message.Split(Environment.NewLine));
        }

        return new FederationPolicy(settings, ConfiguredPaths(FederationOptionsValidator.ValidatePolicy(options), settings));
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
            if (int.TryParse(segments[i], NumberStyles.None, CultureInfo.InvariantCulture, out int position))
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
