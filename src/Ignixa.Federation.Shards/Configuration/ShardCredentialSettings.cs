using Ignixa.Federation.Core.Configuration;
using Microsoft.Extensions.Configuration;

namespace Ignixa.Federation.Shards.Configuration;

/// <summary>
/// The raw-shape rule for a shard credential section (<c>Federation:Shards:{n}:Auth</c>, and <c>WriteAuth</c> when writes
/// are enabled), checked before anything binds it, because binding silently drops what is not usable: an unknown field is
/// ignored, and a present field that is not a single value (<c>null</c>, <c>{}</c>, <c>[]</c>, an object or array) or is
/// blank reads as unset, which can turn a user-assigned managed identity into the host's system-assigned one. Only
/// omitting a field leaves it unset.
/// </summary>
/// <remarks>
/// Every failure names the configuration path and a fixed sentence; neither a value nor a provider-supplied key is
/// echoed (an unknown field is reported at the section, by the list of fields that are allowed).
/// </remarks>
internal static class ShardCredentialSettings
{
    /// <summary>Gets the credential fields, by their canonical names; any other field is refused.</summary>
    internal static IReadOnlyList<string> Fields { get; } = ["Type", "Resource", "ClientId", "TenantId", "SecretName"];

    /// <summary>The failure for a section holding a field that is not one of <see cref="Fields"/>.</summary>
    /// <param name="path">The section's configuration path.</param>
    /// <returns>The path-only failure.</returns>
    internal static string UnknownField(string path) => $"{path}: must hold only Type, Resource, ClientId, TenantId and SecretName.";

    /// <summary>The failure for a present field that is not one non-blank value.</summary>
    /// <param name="path">The section's configuration path.</param>
    /// <param name="field">The field's canonical name.</param>
    /// <returns>The path-only failure.</returns>
    internal static string NotAValue(string path, string field) => $"{path}:{field}: must be a single non-blank value; omit it to leave it unset.";

    /// <summary>The failure for a present section that is not an object of settings.</summary>
    /// <param name="path">The section's configuration path.</param>
    /// <param name="credential">What the section holds, such as <c>credential</c> or <c>write credential</c>.</param>
    /// <returns>The path-only failure.</returns>
    internal static string NotAnObject(string path, string credential) => $"{path}: must be an object holding the {credential}'s settings.";

    /// <summary>
    /// Checks the credential section named <paramref name="key"/> among <paramref name="row"/>'s children, adding one
    /// failure per problem. Presence is judged among the children, so a section written as <c>null</c> or <c>{}</c> is
    /// present; an absent section is not checked.
    /// </summary>
    /// <param name="row">The shard row.</param>
    /// <param name="key">The section key, <c>Auth</c> or <c>WriteAuth</c>.</param>
    /// <param name="path">The section's configuration path, as configured.</param>
    /// <param name="credential">What the section holds, such as <c>credential</c> or <c>write credential</c>, for its message.</param>
    /// <param name="failures">Receives each failure.</param>
    /// <returns>
    /// When the section is present and valid, the exact values that were checked, keyed by the canonical field name (only
    /// the fields present); otherwise <see langword="null"/>. Each setting is read once, so a caller that builds the
    /// credential from these values cannot see a reload that lands after the check.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static IReadOnlyDictionary<string, string>? Check(IConfigurationSection row, string key, string path, string credential, ICollection<string> failures)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(failures);

        IConfigurationSection? section = row.GetChildren().FirstOrDefault(child => string.Equals(child.Key, key, StringComparison.OrdinalIgnoreCase));
        if (section is null)
        {
            return null;
        }

        // One snapshot of the section: its value and each child's key, value and whether it has nested settings.
        string? sectionValue = section.Value;
        (string Key, string? Value, bool Nested)[] children =
            [.. section.GetChildren().Select(child => (child.Key, child.Value, child.GetChildren().Any()))];

        // Some providers report a parent with an empty value alongside its children; any other value, or none, is not an
        // object, and nor is an array (only children at decimal indexes). A decimal key among named fields is an unknown field.
        if (!string.IsNullOrEmpty(sectionValue) || children.Length == 0 || children.All(child => ConfigurationIndex.TryParse(child.Key, out _)))
        {
            failures.Add(NotAnObject(path, credential));
            return null;
        }

        int before = failures.Count;
        if (children.Any(child => !Fields.Contains(child.Key, StringComparer.OrdinalIgnoreCase)))
        {
            failures.Add(UnknownField(path));
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string field in Fields)
        {
            foreach ((_, string? value, bool nested) in children.Where(child => string.Equals(child.Key, field, StringComparison.OrdinalIgnoreCase)))
            {
                if (nested || string.IsNullOrWhiteSpace(value))
                {
                    failures.Add(NotAValue(path, field));
                }
                else
                {
                    values[field] = value;
                }
            }
        }

        return failures.Count == before ? values.AsReadOnly() : null;
    }
}
