using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The allowlist of resource types the federation may place, and how each is placed (ruling R1). Immutable.
/// </summary>
/// <remarks>
/// There is no default rule: a type outside the allowlist is unsupported for create, replace and delete alike. The
/// same policy instance is shared by every router and importer, and <see cref="RoutingSnapshot.PolicyVersion"/> must
/// equal <see cref="Version"/> for a decision to be made.
/// </remarks>
public sealed class PlacementPolicy
{
    private readonly Dictionary<ResourceType, PlacementRule> _rules;

    /// <summary>Initializes a new instance of the <see cref="PlacementPolicy"/> class.</summary>
    /// <param name="version">The positive policy version pinned by routing snapshots.</param>
    /// <param name="rules">One rule per allowlisted type. The rules are copied.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version"/> is not positive.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="rules"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="rules"/> is empty, names a type twice, or holds a null type or an undefined rule.
    /// </exception>
    public PlacementPolicy(int version, IEnumerable<KeyValuePair<ResourceType, PlacementRule>> rules)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentNullException.ThrowIfNull(rules);

        _rules = [];
        foreach ((ResourceType type, PlacementRule rule) in rules)
        {
            if (type is null)
            {
                throw new ArgumentException("A placement rule needs a resource type.", nameof(rules));
            }

            if (!Enum.IsDefined(rule))
            {
                throw new ArgumentException($"Placement rule for '{type}' is undefined.", nameof(rules));
            }

            if (!_rules.TryAdd(type, rule))
            {
                throw new ArgumentException($"Resource type '{type}' has more than one placement rule.", nameof(rules));
            }
        }

        if (_rules.Count == 0)
        {
            throw new ArgumentException("A placement policy must allowlist at least one resource type.", nameof(rules));
        }

        Version = version;
    }

    /// <summary>Gets the policy version.</summary>
    public int Version { get; }

    /// <summary>Gets the placement rule of an allowlisted type.</summary>
    /// <param name="type">The resource type.</param>
    /// <param name="rule">The rule, when <paramref name="type"/> is allowlisted.</param>
    /// <returns><see langword="true"/> when <paramref name="type"/> is allowlisted.</returns>
    public bool TryGetRule(ResourceType type, out PlacementRule rule) => _rules.TryGetValue(type, out rule);
}
