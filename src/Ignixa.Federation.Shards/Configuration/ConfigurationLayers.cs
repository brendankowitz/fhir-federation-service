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
/// The rule applies at every node under such a section, not only the section itself: a role, a type entry or a credential
/// field cleared by a higher-priority source never leaves a lower source's children of that node in force. Read a section
/// through <see cref="Capture"/> to apply it everywhere at once.
/// </para>
/// <para>
/// Only a configuration root exposes its sources. A section, or a copy with one source, is read as merged, as before.
/// A configuration added to a root as a source (<c>AddConfiguration</c>, a <see cref="ChainedConfigurationProvider"/>)
/// is one provider whose children are already merged, and whose <c>TryGet</c> reports an explicit <c>null</c> as absent;
/// when it is itself a root, its sources are expanded in its own precedence order, recursively, in its place. One that
/// cannot be expanded (a section, or any other configuration) is one layer at its position, with its own merged view.
/// Whether it sets a node is read from its parent's enumeration, not <c>TryGet</c>: a node it lists with no children is
/// its clear (whatever the value: <c>null</c>, <c>""</c> or a value), and the cutoff applies over lower sources. A node it
/// lists with an empty value and children of its own is ambiguous (an inner clear over inner children, or an empty parent
/// beside its own children; the inner order cannot be seen), so it is refused. A <c>null</c> value beside children cannot
/// be told from an ordinary parent through a merged view, so it merges: a <c>null</c> clear inside such a layer, over
/// children inside the same layer, is not seen.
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

        var providers = new List<IConfigurationProvider>();
        Expand(root, providers, new HashSet<IConfigurationRoot>(ReferenceEqualityComparer.Instance));
        for (int i = providers.Count - 1; i >= 0; i--)
        {
            // A source that sets the key beside children of its own merges; only one that sets it alone clears.
            Layer layer = Probe(providers[i], path);
            if (layer.Ambiguous)
            {
                // Read as overridden with no value, so the node's shape check refuses it, naming only its path.
                return true;
            }

            if (!layer.Sets || layer.Children)
            {
                continue;
            }

            string? set = layer.Value;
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

            string? value = node.Value;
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

    private static bool HasChildren(IConfigurationProvider provider, string path) => provider.GetChildKeys([], path).Any();

    /// <summary>
    /// Lists the root's sources in precedence order (lowest first), replacing each chained configuration that is a root
    /// with its own sources, recursively. A chained configuration that is not a root, or that chains a root already being
    /// expanded, stays as one layer in its place.
    /// </summary>
    private static void Expand(IConfigurationRoot root, List<IConfigurationProvider> providers, HashSet<IConfigurationRoot> expanding)
    {
        expanding.Add(root);
        foreach (IConfigurationProvider provider in root.Providers)
        {
            if (provider is ChainedConfigurationProvider { Configuration: IConfigurationRoot inner } && !expanding.Contains(inner))
            {
                Expand(inner, providers, expanding);
            }
            else
            {
                providers.Add(provider);
            }
        }

        expanding.Remove(root);
    }

    /// <summary>
    /// What one layer says about a node: whether it sets the node itself, with which value, whether it has children under
    /// it, and whether it is ambiguous. A source reports a set key through <c>TryGet</c>, an explicit <c>null</c> included. A
    /// chained configuration that could not be expanded reports <c>null</c> and <c>""</c> as absent there, so its own
    /// listing of the parent's children decides whether it holds the node; see the type's remarks.
    /// </summary>
    private static Layer Probe(IConfigurationProvider provider, string path)
    {
        bool children = HasChildren(provider, path);
        if (provider is not ChainedConfigurationProvider chained)
        {
            bool sets = provider.TryGet(path, out string? value);
            return new Layer(sets, value, children, Ambiguous: false);
        }

        string key = ConfigurationPath.GetSectionKey(path);
        bool listed = provider.GetChildKeys([], ConfigurationPath.GetParentPath(path))
            .Any(child => string.Equals(child, key, StringComparison.OrdinalIgnoreCase));
        if (!listed)
        {
            return new Layer(Sets: false, Value: null, children, Ambiguous: false);
        }

        string? merged = chained.Configuration[path];
        return new Layer(Sets: true, merged, children, Ambiguous: children && merged is { Length: 0 });
    }

    private readonly record struct Layer(bool Sets, string? Value, bool Children, bool Ambiguous);
}
