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
/// alone, and its shape check refuses it. If a source above the cutoff has children at that node, the node reads as no
/// value instead, whatever the clear's value, because a group over a value is malformed: a lower scalar that would
/// parse, such as a client id, is never used.
/// </para>
/// <para>
/// The rule applies at every node under such a section, not only the section itself: a role, a type entry or a credential
/// field cleared by a higher-priority source never leaves a lower source's children of that node in force. Read a section
/// through <see cref="Capture"/> to apply it everywhere at once.
/// </para>
/// <para>
/// Only a configuration root exposes its sources. A section, or a copy with one source, is read as merged, as before.
/// A configuration added to a root as a source (<c>AddConfiguration</c>, a <see cref="ChainedConfigurationProvider"/>)
/// is one provider whose children are already merged, and whose <c>TryGet</c> reports an explicit <c>null</c> as absent;
/// when it is itself a root, its sources are expanded in its own precedence order, recursively, in its place, and the
/// value a protected node reads is its highest source's own, an explicit <c>null</c> included. One that cannot be expanded
/// (an overlay over a section, or any other configuration that is not a root) cannot show its layers, so if it supplies
/// anything at or below a protected node (a value, an explicit <c>null</c>, an empty value or an empty parent marker) the
/// host refuses to start (<see cref="SectionOverlay"/>). Such an overlay may supply any other setting.
/// </para>
/// </remarks>
internal static class ConfigurationLayers
{
    /// <summary>
    /// Whether the highest source that clears <paramref name="path"/> sits above a source that supplies children under it.
    /// </summary>
    /// <param name="configuration">The configuration; only a root's sources are inspected.</param>
    /// <param name="path">The section's full configuration path.</param>
    /// <param name="value">The clearing value, when the section is overridden.</param>
    /// <returns>
    /// <see langword="true"/> when the merged view would revive children from below a clear, or would read another value
    /// than the highest source sets (a nested root's explicit <c>null</c>, which its chained provider reports as absent).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> or <paramref name="path"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// A chained configuration that is not a root supplies something at or below <paramref name="path"/>
    /// (<see cref="SectionOverlay"/>); no value is echoed.
    /// </exception>
    public static bool OverridesInheritedChildren(IConfiguration configuration, string path, out string? value)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(path);

        value = null;
        if (configuration is not IConfigurationRoot root)
        {
            return false;
        }

        var providers = new List<IConfigurationProvider>();
        var opaque = new List<IConfigurationProvider>();
        Expand(root, providers, opaque, new HashSet<IConfigurationRoot>(ReferenceEqualityComparer.Instance));
        if (opaque.Any(source => Supplies(source, path)))
        {
            // Its layers cannot be seen, so a clear inside it could not be honoured.
            throw new InvalidOperationException(SectionOverlay(path));
        }

        for (int i = providers.Count - 1; i >= 0; i--)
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
                    // A cutoff. A source above it with children at the node makes the shape malformed (a group over a
                    // value), so the node reads as no value and its check refuses it, whatever the clear's value: a
                    // middle scalar that would parse, such as a client id, is never used.
                    bool childrenAbove = false;
                    for (int k = i + 1; k < providers.Count; k++)
                    {
                        childrenAbove |= HasChildren(providers[k], path);
                    }

                    value = childrenAbove ? null : set;
                    return true;
                }
            }

            return false;
        }

        return false;
    }

    /// <summary>
    /// The node's own value as its highest source sets it, an explicit <see langword="null"/> included, for a node
    /// <see cref="OverridesInheritedChildren"/> did not override. A nested root's chained provider reports an explicit
    /// <c>null</c> or empty value as absent, so the merged view would fall through to a lower source's value: a group
    /// (<c>null</c> beside its own children) would read as the lower scalar, and a leaf's <c>null</c> clear as the lower
    /// value. The highest source that sets the key decides instead: with children of its own under the node, the node is
    /// that group with its value; without, its value is the clear.
    /// </summary>
    /// <param name="configuration">The configuration; only a root's sources are inspected.</param>
    /// <param name="path">The node's full configuration path.</param>
    /// <param name="merged">The node's value in the merged view, returned when no source sets the key or there is no root.</param>
    /// <returns>The node's own value.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> or <paramref name="path"/> is <see langword="null"/>.</exception>
    public static string? OwnValue(IConfiguration configuration, string path, string? merged)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(path);
        if (configuration is not IConfigurationRoot root)
        {
            return merged;
        }

        var providers = new List<IConfigurationProvider>();
        Expand(root, providers, opaque: [], new HashSet<IConfigurationRoot>(ReferenceEqualityComparer.Instance));
        for (int i = providers.Count - 1; i >= 0; i--)
        {
            if (providers[i].TryGet(path, out string? set))
            {
                return set;
            }
        }

        return merged;
    }

    /// <summary>
    /// Reads the child <paramref name="key"/> of <paramref name="parent"/>, and everything under it, once, as the layering
    /// rule sees it: any node at or under it, at any depth, that a higher-priority source clears above a lower source's
    /// children (<see cref="OverridesInheritedChildren"/>) reads as the clearing value alone, so none of those children
    /// stays in force. Returns the captured parent, whose only child is that subtree, for a shape check to read.
    /// </summary>
    /// <param name="parent">The parent section, as merged.</param>
    /// <param name="key">The child's key; presence is judged among <paramref name="parent"/>'s children.</param>
    /// <param name="layers">The configuration root, whose sources are inspected, or <see langword="null"/> to read merged values.</param>
    /// <param name="presenceOnly">
    /// Which nodes, by full path, to record by presence alone, as an explicit <see langword="null"/>, without reading their
    /// value or anything under them; <see langword="null"/> records none.
    /// </param>
    /// <returns>A read-only copy of <paramref name="parent"/> holding only the captured child, or nothing when it is absent.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> or <paramref name="key"/> is <see langword="null"/>.</exception>
    public static IConfigurationSection Capture(IConfigurationSection parent, string key, IConfiguration? layers, Func<string, bool>? presenceOnly = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(key);

        var settings = new List<KeyValuePair<string, string?>>();
        var pending = new Stack<IConfigurationSection>(
            parent.GetChildren().Where(child => string.Equals(child.Key, key, StringComparison.OrdinalIgnoreCase)));
        while (pending.TryPop(out IConfigurationSection? node))
        {
            if (presenceOnly is not null && presenceOnly(node.Path))
            {
                settings.Add(new(node.Path, null));
                continue;
            }

            if (layers is not null && OverridesInheritedChildren(layers, node.Path, out string? cleared))
            {
                settings.Add(new(node.Path, cleared));
                continue;
            }

            string? value = layers is null ? node.Value : OwnValue(layers, node.Path, node.Value);
            bool leaf = true;
            foreach (IConfigurationSection child in node.GetChildren())
            {
                leaf = false;
                pending.Push(child);
            }

            if (leaf || value is not null)
            {
                settings.Add(new(node.Path, value));
            }
        }

        return new ConfigurationCapture(settings).GetSection(parent.Path);
    }

    /// <summary>The refusal for a section overlay that supplies a grant or credential: the path and the supported route.</summary>
    /// <param name="path">The protected node's full configuration path.</param>
    /// <returns>The path-only failure.</returns>
    public static string SectionOverlay(string path) =>
        $"{path}: grants and credentials must come from a root or directly added configuration source, not a section overlay "
        + "(AddConfiguration over a section); add them directly or chain the root instead.";

    private static bool HasChildren(IConfigurationProvider provider, string path) => provider.GetChildKeys([], path).Any();

    // Whether the provider lists the node among its parent's children (any value, an explicit null or an empty marker) or
    // has anything under it. A chained provider's TryGet reports null and empty values as absent, so it is not used.
    private static bool Supplies(IConfigurationProvider provider, string path) =>
        HasChildren(provider, path)
        || provider.GetChildKeys([], ConfigurationPath.GetParentPath(path))
            .Any(key => string.Equals(key, ConfigurationPath.GetSectionKey(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Lists the root's sources in precedence order (lowest first), replacing each chained configuration that is a root
    /// with its own sources, recursively; a chained configuration that is not a root, or that chains a root already being
    /// expanded, goes to <paramref name="opaque"/>.
    /// </summary>
    private static void Expand(
        IConfigurationRoot root, List<IConfigurationProvider> providers, List<IConfigurationProvider> opaque, HashSet<IConfigurationRoot> expanding)
    {
        expanding.Add(root);
        foreach (IConfigurationProvider provider in root.Providers)
        {
            if (provider is not ChainedConfigurationProvider chained)
            {
                providers.Add(provider);
            }
            else if (chained.Configuration is IConfigurationRoot inner && !expanding.Contains(inner))
            {
                Expand(inner, providers, opaque, expanding);
            }
            else
            {
                opaque.Add(provider);
            }
        }

        expanding.Remove(root);
    }
}
