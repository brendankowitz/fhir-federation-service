using Ignixa.Federation.Api.Authorization;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Shards.Configuration;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The trusted <c>Federation:Host</c> configuration of the public search surface: the public base every link is built
/// from, the one caller token issuer and audience, and the app-role read grants. The write switch and write grants
/// (vNext V1) are not read here: they come from the host's one <see cref="FederationPolicy"/> copy
/// (<see cref="Writes.WriteSettings"/>).
/// </summary>
/// <remarks>
/// Links are built only from <see cref="PublicBase"/>, never from the request's <c>Host</c> or forwarding headers.
/// Failures name the configuration key and never repeat its value.
/// </remarks>
internal sealed class SearchHostSettings
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "Federation:Host";

    private const int MaxPublicBaseLength = 2048;

    private SearchHostSettings(
        string publicBase,
        Uri authority,
        string issuer,
        string audience,
        IReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> roleGrants)
    {
        PublicBase = publicBase;
        Authority = authority;
        Issuer = issuer;
        Audience = audience;
        RoleGrants = roleGrants;
    }

    /// <summary>Gets the absolute HTTPS public base, without a trailing slash, query, fragment or user information.</summary>
    public string PublicBase { get; }

    /// <summary>Gets the trusted HTTPS discovery authority for caller tokens.</summary>
    public Uri Authority { get; }

    /// <summary>Gets the one trusted caller token issuer.</summary>
    public string Issuer { get; }

    /// <summary>Gets the one trusted caller token audience.</summary>
    public string Audience { get; }

    /// <summary>Gets the app role value to the resource types it may read.</summary>
    public IReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> RoleGrants { get; }

    /// <summary>
    /// Whether <paramref name="other"/> holds the same public base, authority, issuer, audience and grants (the same roles,
    /// each with the same types in the same order).
    /// </summary>
    /// <param name="other">The settings to compare with, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when all are equal.</returns>
    public bool SameAs(SearchHostSettings? other) =>
        other is not null
        && string.Equals(PublicBase, other.PublicBase, StringComparison.Ordinal)
        && Authority == other.Authority
        && string.Equals(Issuer, other.Issuer, StringComparison.Ordinal)
        && string.Equals(Audience, other.Audience, StringComparison.Ordinal)
        && RoleGrants.Count == other.RoleGrants.Count
        && RoleGrants.All(grant => other.RoleGrants.TryGetValue(grant.Key, out IReadOnlyCollection<ResourceType>? types) && grant.Value.SequenceEqual(types));

    /// <summary>Reads the section.</summary>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>
    /// The settings, or <see langword="null"/> when no read setting is present and search is not configured. Write-only
    /// settings (<c>WriteRoles</c>) never make a host a read host.
    /// </returns>
    /// <exception cref="InvalidOperationException">A read setting is present but a value is missing or invalid.</exception>
    public static SearchHostSettings? Read(IConfiguration configuration)
    {
        IConfigurationSection section = configuration.GetSection(SectionName);

        // As in v1, a present section configures search (Exists: a value, even an empty one, or children), so an empty
        // string or array still fails on its missing settings. The one exception is a section whose only child is the
        // write-only WriteRoles, which some providers report with an empty parent value: that is not a read host.
        IConfigurationSection[] children = [.. section.GetChildren()];
        bool readHost = children.Length == 0
            ? section.Value is not null
            : !string.IsNullOrEmpty(section.Value)
                || children.Any(child => !string.Equals(child.Key, "WriteRoles", StringComparison.OrdinalIgnoreCase));
        if (!readHost)
        {
            return null;
        }

        string publicBase = ReadPublicBase(section["PublicBaseUrl"]) ?? throw Invalid("PublicBaseUrl");
        Uri authority = Uri.TryCreate(section["Authority"], UriKind.Absolute, out Uri? parsed)
            && parsed.Scheme == Uri.UriSchemeHttps
            && parsed.UserInfo.Length == 0
            && parsed.Query.Length == 0
            && parsed.Fragment.Length == 0
                ? parsed
                : throw Invalid("Authority");
        string issuer = NonBlank(section["Issuer"]) ?? throw Invalid("Issuer");
        string audience = NonBlank(section["Audience"]) ?? throw Invalid("Audience");

        // Read as strictly as WriteRoles (RoleGrantSettings); an absent section still grants nothing, as in v1. A
        // higher-priority source that sets Roles itself overrides the grants below it, and is not an object of roles.
        if (ConfigurationLayers.OverridesInheritedChildren(configuration, $"{SectionName}:Roles", out _)
            || !RoleGrantSettings.TryRead(section, "Roles", out Dictionary<string, IReadOnlyCollection<ResourceType>>? grants))
        {
            throw Invalid("Roles");
        }

        return new SearchHostSettings(
            publicBase, authority, issuer, audience, (grants ?? new Dictionary<string, IReadOnlyCollection<ResourceType>>(StringComparer.Ordinal)).AsReadOnly());
    }

    private static string? ReadPublicBase(string? value)
    {
        // The configured spelling is what links carry, so it is checked as text as well as parsed.
        if (value is null
            || value.Length > MaxPublicBaseLength
            || value.AsSpan().IndexOfAny('?', '#') >= 0
            || !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length != 0
            || !value.StartsWith("https://", StringComparison.Ordinal))
        {
            return null;
        }

        return value.TrimEnd('/');
    }

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static InvalidOperationException Invalid(string key) =>
        new($"{SectionName}:{key} is missing or invalid.");
}
