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

    /// <summary>
    /// The first admission gate: checks a write against the allowlist using only the input, before any catalog I/O.
    /// </summary>
    /// <remarks>
    /// Admission must call this before reading the placement catalog, so an unsupported type or a key of the wrong
    /// kind is refused without a directory read, a seed, or a claim. <see cref="ShardRouter"/> applies the same checks
    /// first, so a snapshot read in error can never turn a screened-out write into a decision.
    /// </remarks>
    /// <param name="input">The write being admitted.</param>
    /// <returns>
    /// <see langword="null"/> when the input passes. Otherwise, a rejection with
    /// <see cref="PlacementRejectReason.UnsupportedType"/> for a type outside the allowlist, or with
    /// <see cref="PlacementRejectReason.KeyKindMismatch"/> for a create or replace key whose kind is not the one the
    /// type's rule derives.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="input"/> is not a create, replace or delete.</exception>
    public Reject? Screen(PlacementInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        (ResourceType type, PlacementKey? key) = input switch
        {
            CreatePlacement create => (create.Type, create.Key),
            ReplacePlacement replace => (replace.Identity.Type, replace.Key),
            DeletePlacement delete => (delete.Identity.Type, (PlacementKey?)null),
            _ => throw new ArgumentException("Unknown placement input.", nameof(input)),
        };

        if (!TryGetRule(type, out PlacementRule rule))
        {
            return new Reject(PlacementRejectReason.UnsupportedType);
        }

        PlacementKeyKind expected = rule == PlacementRule.Partition ? PlacementKeyKind.Partition : PlacementKeyKind.Resource;
        return key is not null && key.Kind != expected ? new Reject(PlacementRejectReason.KeyKindMismatch) : null;
    }
}
