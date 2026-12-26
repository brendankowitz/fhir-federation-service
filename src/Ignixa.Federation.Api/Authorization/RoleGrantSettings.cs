using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Api.Authorization;

/// <summary>
/// Reads an app-role grant section (<c>Federation:Host:Roles</c> or <c>Federation:Host:WriteRoles</c>) strictly: an
/// object of role names, each an array of resource types. Every other present shape is refused rather than read as some
/// other set of grants, so a misconfigured section fails startup instead of silently granting nothing or the wrong types.
/// </summary>
/// <remarks>
/// Refused: an explicit <c>null</c>, an empty object or array, a scalar, a value alongside nested settings (at the
/// section, a role or a type entry), a role whose types are not an array, a type entry that is not a single value at a
/// <see cref="ConfigurationIndex"/> or repeats another's number (<c>1</c> and <c>01</c>), a value that is not a resource type, and a role name of ASCII digits only (what an
/// array of type arrays binds to; numeric role names are not supported). A section or role must have children and carry
/// no non-empty value of its own (some providers give a parent an empty value); the JSON provider reads <c>[]</c> as an
/// empty value and <c>null</c> or <c>{}</c> as no value. Presence is judged among the parent's children, so a section
/// written as <c>null</c> or <c>{}</c> is present.
/// </remarks>
internal static class RoleGrantSettings
{
    /// <summary>Reads the grant section <paramref name="key"/> under <paramref name="host"/>.</summary>
    /// <param name="host">The <c>Federation:Host</c> section.</param>
    /// <param name="key">The grant section's key.</param>
    /// <param name="grants">The grants; <see langword="null"/> when the section is absent or invalid.</param>
    /// <returns><see langword="false"/> when the section is present and invalid.</returns>
    public static bool TryRead(
        IConfigurationSection host, string key, out Dictionary<string, IReadOnlyCollection<ResourceType>>? grants)
    {
        grants = null;
        IConfigurationSection? section = host.GetChildren()
            .FirstOrDefault(child => string.Equals(child.Key, key, StringComparison.OrdinalIgnoreCase));
        if (section is null)
        {
            return true;
        }

        if (!IsGroup(section))
        {
            return false;
        }

        var read = new Dictionary<string, IReadOnlyCollection<ResourceType>>(StringComparer.Ordinal);
        foreach (IConfigurationSection role in section.GetChildren())
        {
            if (role.Key.All(char.IsAsciiDigit) || !IsGroup(role))
            {
                return false;
            }

            var types = new List<ResourceType>();
            var indexes = new HashSet<int>();
            foreach (IConfigurationSection type in role.GetChildren())
            {
                // Each type entry is a single value at an index: one that also had nested settings would grant its value
                // and silently ignore the rest. Two keys with one number (1 and 01) would sort in either order.
                if (!ConfigurationIndex.TryParse(type.Key, out int index) || !indexes.Add(index) || type.GetChildren().Any()
                    || !ResourceType.TryParse(type.Value, out ResourceType? parsed))
                {
                    return false;
                }

                types.Add(parsed);
            }

            read.Add(role.Key, types.AsReadOnly());
        }

        grants = read;
        return true;
    }

    private static bool IsGroup(IConfigurationSection section) => string.IsNullOrEmpty(section.Value) && section.GetChildren().Any();
}
