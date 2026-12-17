using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Proposes the shard a new placement key should be claimed on, by rendezvous hashing over shard aliases (design §1).
/// </summary>
/// <remarks>
/// <para>
/// The key's SHA-256 digest selects one of 65,536 buckets (its first two bytes). Each alias scores
/// <c>SHA-256(frame("IPS1", bucket, alias))</c> and the greatest unsigned score wins; equal scores go to the ordinally
/// smallest alias. The result depends only on the key and the set of aliases, never on registry order, shard ids or
/// URLs, and adding a shard moves keys only onto the new shard.
/// </para>
/// <para>
/// The seed is a proposal, not a route. A key routes to the shard its persisted assignment names; the seed only picks
/// what an admission claims when no assignment exists yet, so changing it never moves stored data.
/// </para>
/// </remarks>
public static class PlacementSeed
{
    private static readonly byte[] Magic = "IPS1"u8.ToArray();

    /// <summary>Proposes the shard for <paramref name="key"/> among every shard in <paramref name="registry"/>.</summary>
    /// <param name="key">The placement key.</param>
    /// <param name="registry">The shards that may be proposed.</param>
    /// <returns>The proposed shard's alias.</returns>
    public static ShardAlias Propose(PlacementKey key, ShardRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(registry);

        byte[] bucket = new byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16BigEndian(bucket, Bucket(key));
        return SelectHighest(
            registry.Shards.Select(shard => shard.Alias),
            alias => SHA256.HashData(PlacementFraming.Frame(Magic, bucket, Encoding.UTF8.GetBytes(alias.Value))));
    }

    /// <summary>Gets the bucket of <paramref name="key"/>: the first two bytes of its SHA-256 digest, big-endian.</summary>
    internal static ushort Bucket(PlacementKey key) =>
        BinaryPrimitives.ReadUInt16BigEndian(SHA256.HashData(Convert.FromHexString(key.Value)));

    /// <summary>
    /// Selects the alias with the greatest unsigned lexicographic score, breaking ties by the ordinally smallest alias.
    /// </summary>
    internal static ShardAlias SelectHighest(IEnumerable<ShardAlias> aliases, Func<ShardAlias, byte[]> score)
    {
        ShardAlias? best = null;
        byte[] bestScore = [];
        foreach (ShardAlias alias in aliases)
        {
            byte[] candidate = score(alias);
            int order = best is null ? 1 : candidate.AsSpan().SequenceCompareTo(bestScore);
            if (order > 0 || (order == 0 && string.CompareOrdinal(alias.Value, best!.Value) < 0))
            {
                best = alias;
                bestScore = candidate;
            }
        }

        return best ?? throw new ArgumentException("A placement needs at least one shard.", nameof(aliases));
    }
}
