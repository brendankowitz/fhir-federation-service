using System.Collections.Frozen;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One write activation's alias-to-<see cref="ShardId"/> bindings, as the activation persists them. Once writes have
/// been activated an alias is never renamed or reused: a renamed shard is a new shard with a new lineage.
/// </summary>
/// <remarks>
/// The checks only refuse, and they mean something only for bindings read from the activation's persisted record;
/// constructing a value binds nothing.
/// </remarks>
public sealed class ActivationShardBindings
{
    private readonly FrozenDictionary<ShardAlias, ShardId> _idByAlias;
    private readonly FrozenDictionary<ShardId, ShardAlias> _aliasById;

    /// <summary>Creates the bindings of one activation.</summary>
    /// <param name="activationId">The write activation.</param>
    /// <param name="bindings">Every shard's alias and id in that activation.</param>
    /// <exception cref="ArgumentException">
    /// An empty activation; no binding or a <see langword="null"/> one; or a duplicate alias or id.
    /// </exception>
    public ActivationShardBindings(Guid activationId, IEnumerable<ShardAliasBinding> bindings)
    {
        ActivationId = EvidenceGuard.Nonempty(activationId, nameof(activationId));
        ShardAliasBinding[] all = bindings?.ToArray() ?? [];
        if (all.Length == 0 || all.Any(binding => binding is null))
        {
            throw new ArgumentException("Expected at least one binding and no null binding.", nameof(bindings));
        }

        if (all.DistinctBy(binding => binding.Alias).Count() != all.Length || all.DistinctBy(binding => binding.Shard).Count() != all.Length)
        {
            throw new ArgumentException("Expected each alias and each shard id once.", nameof(bindings));
        }

        Bindings = Array.AsReadOnly([.. all.OrderBy(binding => binding.Alias.Value, StringComparer.Ordinal)]);
        _idByAlias = all.ToFrozenDictionary(binding => binding.Alias, binding => binding.Shard);
        _aliasById = all.ToFrozenDictionary(binding => binding.Shard, binding => binding.Alias);
    }

    /// <summary>Gets the write activation the bindings belong to.</summary>
    public Guid ActivationId { get; }

    /// <summary>Gets the bindings in ordinal alias order.</summary>
    public IReadOnlyList<ShardAliasBinding> Bindings { get; }

    /// <summary>Fails closed unless <paramref name="alias"/> is bound to exactly <paramref name="shard"/>.</summary>
    /// <param name="alias">The alias a request names.</param>
    /// <param name="shard">The registry id the alias resolves to now.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="PlacementUnavailableException">Unbound, or bound to another id.</exception>
    public void Verify(ShardAlias alias, ShardId shard)
    {
        ArgumentNullException.ThrowIfNull(alias);
        ArgumentNullException.ThrowIfNull(shard);
        if (!_idByAlias.TryGetValue(alias, out ShardId? bound) || bound != shard)
        {
            throw new PlacementUnavailableException();
        }
    }

    /// <summary>
    /// Fails closed if any alias maps to another id, or any id to another alias, in <paramref name="earlier"/>.
    /// Providers check against every earlier activation. Added and removed shards are consistent.
    /// </summary>
    /// <param name="earlier">An earlier activation's bindings.</param>
    /// <exception cref="ArgumentNullException"><paramref name="earlier"/> is <see langword="null"/>.</exception>
    /// <exception cref="PlacementUnavailableException">A rename or reuse.</exception>
    public void VerifyConsistentWith(ActivationShardBindings earlier)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        foreach (ShardAliasBinding binding in Bindings)
        {
            bool reused = earlier._idByAlias.TryGetValue(binding.Alias, out ShardId? id) && id != binding.Shard;
            bool renamed = earlier._aliasById.TryGetValue(binding.Shard, out ShardAlias? alias) && alias != binding.Alias;
            if (reused || renamed)
            {
                throw new PlacementUnavailableException();
            }
        }
    }
}
