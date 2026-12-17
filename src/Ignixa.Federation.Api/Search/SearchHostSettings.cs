using System.Collections.ObjectModel;
using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The trusted <c>Federation:Host</c> configuration of the public search surface: the public base every link is built
/// from, the one caller token issuer and audience, the app-role read grants and, separately, the app-role write grants
/// with the <c>Federation:Writes:Enabled</c> switch (vNext V1).
/// </summary>
/// <remarks>
/// Links are built only from <see cref="PublicBase"/>, never from the request's <c>Host</c> or forwarding headers.
/// Failures name the configuration key and never repeat its value.
/// </remarks>
internal sealed class SearchHostSettings
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "Federation:Host";

    /// <summary>The switch that admits owner-qualified writes; off unless set to <c>true</c>.</summary>
    public const string WritesEnabledPath = $"{WritesPath}:{WritesEnabledKey}";

    private const string WritesPath = "Federation:Writes";
    private const string WritesEnabledKey = "Enabled";

    private const int MaxPublicBaseLength = 2048;

    private SearchHostSettings(
        string publicBase,
        Uri authority,
        string issuer,
        string audience,
        IReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> roleGrants,
        IReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> writeRoleGrants,
        bool writesEnabled)
    {
        PublicBase = publicBase;
        Authority = authority;
        Issuer = issuer;
        Audience = audience;
        RoleGrants = roleGrants;
        WriteRoleGrants = writeRoleGrants;
        WritesEnabled = writesEnabled;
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
    /// Gets the app role value to the resource types it may write (<c>WriteRoles</c>). No role appears in both this and
    /// <see cref="RoleGrants"/>, so a role either reads or writes.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> WriteRoleGrants { get; }

    /// <summary>Gets a value indicating whether owner-qualified writes are admitted (<see cref="WritesEnabledPath"/>).</summary>
    public bool WritesEnabled { get; }

    /// <summary>
    /// Reads <see cref="WritesEnabledPath"/> strictly: only omitting it means off; otherwise it must be one scalar that is
    /// <c>true</c> or <c>false</c> in any letter case once surrounding white space (<see cref="string.Trim()"/>) is removed.
    /// Anything else, including an empty value, an explicit JSON <c>null</c>, an empty object, a section with children or a
    /// value padded with NUL characters, fails rather than reading as off. <see cref="bool.TryParse(string, out bool)"/> is
    /// deliberately not used: it also strips NUL characters.
    /// </summary>
    /// <remarks>
    /// Presence is decided among the parent's children: a JSON <c>null</c> or <c>{}</c> is a key with neither a value nor
    /// children, which <c>Exists()</c> would report as absent.
    /// </remarks>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>Whether writes are enabled.</returns>
    /// <exception cref="InvalidOperationException">The switch is present but not a boolean scalar; the message names the key only.</exception>
    public static bool ReadWritesEnabled(IConfiguration configuration)
    {
        IConfigurationSection? setting = configuration.GetSection(WritesPath).GetChildren()
            .FirstOrDefault(child => string.Equals(child.Key, WritesEnabledKey, StringComparison.OrdinalIgnoreCase));
        if (setting is null)
        {
            return false;
        }

        if (setting.GetChildren().Any())
        {
            throw new InvalidOperationException($"{WritesEnabledPath} must be true or false, not a section.");
        }

        string? value = setting.Value;
        return value is null ? throw new InvalidOperationException($"{WritesEnabledPath} must be true or false, not null or an empty object.")
            : value.Trim() is var trimmed && string.Equals(trimmed, bool.TrueString, StringComparison.OrdinalIgnoreCase) ? true
            : string.Equals(trimmed, bool.FalseString, StringComparison.OrdinalIgnoreCase) ? false
            : throw new InvalidOperationException($"{WritesEnabledPath} must be true or false.");
    }

    /// <summary>Reads the section.</summary>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>
    /// The settings, or <see langword="null"/> when no read setting is present and search is not configured. Write-only
    /// settings (<c>WriteRoles</c>) never make a host a read host.
    /// </returns>
    /// <exception cref="InvalidOperationException">A read setting is present but a value is missing or invalid, or the write switch is invalid.</exception>
    public static SearchHostSettings? Read(IConfiguration configuration)
    {
        IConfigurationSection section = configuration.GetSection(SectionName);
        bool readHost = !string.IsNullOrEmpty(section.Value)
            || section.GetChildren().Any(child => !string.Equals(child.Key, "WriteRoles", StringComparison.OrdinalIgnoreCase));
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

        IReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> grants = ReadGrants(section, "Roles");

        // WriteRoles is a write-only setting: read and validated only when writes are enabled, so a stale value cannot
        // stop a read-only host.
        bool writesEnabled = ReadWritesEnabled(configuration);
        IReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> writeGrants = writesEnabled
            ? ReadGrants(section, "WriteRoles")
            : ReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>>.Empty;
        if (writeGrants.Keys.Any(grants.ContainsKey))
        {
            // Independent roles (vNext V1): a role that read and wrote would let a read grant write.
            throw new InvalidOperationException($"{SectionName}:WriteRoles must not name a role that {SectionName}:Roles also names.");
        }

        return new SearchHostSettings(publicBase, authority, issuer, audience, grants, writeGrants, writesEnabled);
    }

    private static ReadOnlyDictionary<string, IReadOnlyCollection<ResourceType>> ReadGrants(IConfigurationSection section, string key)
    {
        var grants = new Dictionary<string, IReadOnlyCollection<ResourceType>>(StringComparer.Ordinal);
        foreach (IConfigurationSection role in section.GetSection(key).GetChildren())
        {
            var types = new List<ResourceType>();
            foreach (IConfigurationSection type in role.GetChildren())
            {
                types.Add(ResourceType.TryParse(type.Value, out ResourceType? parsedType) ? parsedType : throw Invalid(key));
            }

            if (types.Count == 0)
            {
                throw Invalid(key);
            }

            grants.Add(role.Key, types.AsReadOnly());
        }

        return grants.AsReadOnly();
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
