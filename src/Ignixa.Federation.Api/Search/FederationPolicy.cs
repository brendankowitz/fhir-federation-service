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
internal sealed class FederationPolicy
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

        return new FederationPolicy(settings, [.. FederationOptionsValidator.ValidatePolicy(options)]);
    }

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
