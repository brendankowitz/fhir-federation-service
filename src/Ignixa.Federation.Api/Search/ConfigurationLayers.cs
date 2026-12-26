namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The layering rule for the grant and credential sections (<c>Federation:Host:Roles</c>, <c>Federation:Host:WriteRoles</c>,
/// <c>Federation:Shards:{n}:Auth</c> and <c>Federation:Shards:{n}:WriteAuth</c>). A configuration source that sets such a
/// section's key itself (a value, <c>null</c>, <c>""</c> or <c>[]</c>) and supplies no children of its own overrides it: the merged view still shows a
/// lower-priority source's children under that key, and reading those would keep the grants or credential the override
/// meant to replace. So the override wins, the section reads as the override's value, and its shape check refuses it.
/// </summary>
/// <remarks>
/// Only a configuration root exposes its sources; any other <see cref="IConfiguration"/> (such as an in-memory copy, which
/// has one source) is read as merged, as before.
/// </remarks>
internal static class ConfigurationLayers
{
    /// <summary>Whether <paramref name="path"/> (a full key) is a grant or credential section the layering rule covers.</summary>
    /// <param name="path">The full configuration path.</param>
    /// <returns><see langword="true"/> for the four sections.</returns>
    public static bool IsGrantOrCredential(string path)
    {
        string[] segments = path.Split(ConfigurationPath.KeyDelimiter);
        return segments.Length switch
        {
            3 => Is(segments[0], "Federation") && Is(segments[1], "Host") && (Is(segments[2], "Roles") || Is(segments[2], "WriteRoles")),
            4 => Is(segments[0], "Federation") && Is(segments[1], "Shards") && (Is(segments[3], "Auth") || Is(segments[3], "WriteAuth")),
            _ => false,
        };

        static bool Is(string segment, string name) => string.Equals(segment, name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether, in priority order, the highest source that sets <paramref name="path"/> itself, with no children of its own
    /// under it, sits above a source that supplies children under it.
    /// </summary>
    /// <param name="configuration">The configuration; only a root's sources are inspected.</param>
    /// <param name="path">The full configuration path.</param>
    /// <param name="value">The overriding value, when it overrides.</param>
    /// <returns><see langword="true"/> when the override hides inherited children.</returns>
    public static bool OverridesInheritedChildren(IConfiguration configuration, string path, out string? value)
    {
        value = null;
        if (configuration is not IConfigurationRoot root)
        {
            return false;
        }

        IConfigurationProvider[] providers = [.. root.Providers];
        for (int i = providers.Length - 1; i >= 0; i--)
        {
            if (!providers[i].TryGet(path, out string? set))
            {
                continue;
            }

            // A source that sets the key and also supplies children under it is one source's group with a parent value
            // (the command line reports an empty one), not an override: the shape checks judge that value.
            if (providers[i].GetChildKeys([], path).Any())
            {
                return false;
            }

            for (int j = i - 1; j >= 0; j--)
            {
                if (providers[j].GetChildKeys([], path).Any())
                {
                    value = set;
                    return true;
                }
            }

            return false;
        }

        return false;
    }
}
