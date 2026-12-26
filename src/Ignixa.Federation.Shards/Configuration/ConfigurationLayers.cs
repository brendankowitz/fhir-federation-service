using Microsoft.Extensions.Configuration;

namespace Ignixa.Federation.Shards.Configuration;

/// <summary>
/// The layering rule for a configuration section that must not be inherited piecemeal, such as a shard credential or an
/// app-role grant list. The merged view of a configuration root shows the children of every source, so a higher-priority
/// source that sets the section's key itself (a value, <c>null</c>, <c>""</c> or <c>[]</c>) with no children of its own,
/// a clear, would not hide a lower source's children: reading the merged view would revive them.
/// </summary>
/// <remarks>
/// <para>
/// The highest clearing source is a cutoff. Sources above it may supply children (including one that reports the key with
/// an empty value beside children of its own, as the command line does: that is its group, not a clear), and those merge.
/// Children from a source below the cutoff must not be revived, so the section is overridden, read as the clearing value
/// alone, and its shape check refuses it.
/// </para>
/// <para>
/// Only a configuration root exposes its sources. A section, or a copy with one source, is read as merged, as before.
/// </para>
/// </remarks>
public static class ConfigurationLayers
{
    /// <summary>
    /// Whether the highest source that clears <paramref name="path"/> sits above a source that supplies children under it.
    /// </summary>
    /// <param name="configuration">The configuration; only a root's sources are inspected.</param>
    /// <param name="path">The section's full configuration path.</param>
    /// <param name="value">The clearing value, when the section is overridden.</param>
    /// <returns><see langword="true"/> when the merged view would revive children from below a clear.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> or <paramref name="path"/> is <see langword="null"/>.</exception>
    public static bool OverridesInheritedChildren(IConfiguration configuration, string path, out string? value)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(path);

        value = null;
        if (configuration is not IConfigurationRoot root)
        {
            return false;
        }

        IConfigurationProvider[] providers = [.. root.Providers];
        for (int i = providers.Length - 1; i >= 0; i--)
        {
            // A source that sets the key beside children of its own merges; only one that sets it alone clears.
            if (!providers[i].TryGet(path, out string? set) || HasChildren(providers[i], path))
            {
                continue;
            }

            for (int j = i - 1; j >= 0; j--)
            {
                if (HasChildren(providers[j], path))
                {
                    value = set;
                    return true;
                }
            }

            return false;
        }

        return false;
    }

    private static bool HasChildren(IConfigurationProvider provider, string path) => provider.GetChildKeys([], path).Any();
}
