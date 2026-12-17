using Ignixa.Federation.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The startup check of the <c>Federation</c> policy rules that need no backend profile: the release, limits, deadlines,
/// tokens and chain resolution (<see cref="FederationOptionsValidator.ValidatePolicy"/>). It runs when the host starts, after
/// the builder's own checks and before any hosted worker, so an invalid setting fails startup before any capability view,
/// admission or shard call. Each failure names its configuration path and never a configured value.
/// </summary>
internal sealed class FederationPolicy
{
    /// <summary>Gets the failures found in the startup configuration; empty when it is valid.</summary>
    public IReadOnlyList<string> Failures { get; private set; } = [];

    /// <summary>Registers the check to run when the host starts.</summary>
    public static void AddStartupCheck(IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<FederationPolicy>, Validator>();
        services.AddOptions<FederationPolicy>()
            .Configure<IConfiguration>((policy, configuration) => policy.Failures = Check(configuration))
            .ValidateOnStart();
    }

    private static List<string> Check(IConfiguration configuration)
    {
        FederationOptions options;
        try
        {
            options = PrimarySearchState.Bind(PrimarySearchState.Snapshot(configuration));
        }
        catch (InvalidOperationException malformed)
        {
            // Bind's message names only the setting's path.
            return [malformed.Message];
        }

        return [.. FederationOptionsValidator.ValidatePolicy(options)];
    }

    private sealed class Validator : IValidateOptions<FederationPolicy>
    {
        public ValidateOptionsResult Validate(string? name, FederationPolicy options) =>
            options.Failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(options.Failures);
    }
}
