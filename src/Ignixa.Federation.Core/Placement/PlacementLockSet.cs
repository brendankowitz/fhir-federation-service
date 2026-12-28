namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The complete declared mutation lock set K of one placement unit: keyed lock identifiers only, distinct, in
/// canonical lock order and from one identity-key lineage. It is never empty and never holds more than
/// <see cref="MaxKeys"/> keys.
/// </summary>
/// <remarks>
/// <para>
/// An empty set cannot authorize mutation, so none can be constructed. Canonical order is the acquisition order:
/// <see cref="PlacementLockClass.Ledger"/>, <see cref="PlacementLockClass.Placement"/>,
/// <see cref="PlacementLockClass.Identity"/>, <see cref="PlacementLockClass.EvidenceHead"/>, then ordinal
/// <see cref="PlacementLockKey.Keyed"/> within a class. Existing immutable assignment lookups need no lock, and the
/// transactional counter C is never part of K: it is always acquired last. Nor are control stages M and E
/// (<see cref="PlacementControlStages"/>): they are taken before K, and never appear in a manifest's affected keys.
/// </para>
/// <para>
/// The set holds no reversible bytes, so it can be persisted as a manifest's affected keys and as the K part of a
/// pending-seal obligation, and recovery reacquires exactly it. A control change's obligation would also hold its
/// control keys, which are never locked, but the Part 1 candidate excludes control-bearing units and its manifest has
/// no <c>controlKeys</c> member (reserved for control evidence, #187). Instances are immutable and safe to share across
/// threads.
/// <see cref="ToString"/> reveals only the size and lineage.
/// </para>
/// </remarks>
public sealed class PlacementLockSet : IEquatable<PlacementLockSet>
{
    /// <summary>
    /// The most distinct keys a set may hold: 8,192, the affected-key cap of an evidence manifest
    /// (<see cref="Evidence.EvidenceManifest.MaxAffectedKeys"/>). A set is a unit's K, which its manifest persists, so
    /// bounding it here refuses an oversized unit before it takes a lock or appends any evidence. The largest supported
    /// unit, a bundle of 1,000 creates, needs 6,003 under the current catalog and ledger lock derivations, and at most
    /// 7,003 even if its claim's identities did not overlap its targets.
    /// </summary>
    public const int MaxKeys = 8192;

    private readonly PlacementLockKey[] _keys;

    private PlacementLockSet(PlacementLockKey[] canonical)
    {
        _keys = canonical;
        Keys = Array.AsReadOnly(canonical);
    }

    /// <summary>Gets the keys in canonical lock order; never empty.</summary>
    public IReadOnlyList<PlacementLockKey> Keys { get; }

    /// <summary>Gets the identity-key lineage every key shares.</summary>
    public string KeyId => _keys[0].KeyId;

    /// <summary>Normalizes <paramref name="keys"/>: duplicates are removed and the result is put in canonical order.</summary>
    /// <param name="keys">The keys to lock, including absent keys; the sequence is copied.</param>
    /// <returns>The normalized set.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="keys"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="keys"/> is empty, holds a <see langword="null"/> key, mixes identity-key lineages or has more than
    /// <see cref="MaxKeys"/> distinct keys.
    /// </exception>
    public static PlacementLockSet Create(IEnumerable<PlacementLockKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        PlacementLockKey[] copy = [.. keys];
        if (Array.IndexOf(copy, null) >= 0)
        {
            throw new ArgumentException("A lock set cannot hold a null key.", nameof(keys));
        }

        Array.Sort(copy);
        PlacementLockKey[] distinct = [.. copy.Distinct()];
        return Validated(distinct, nameof(keys));
    }

    /// <summary>
    /// Accepts <paramref name="keys"/> only if it is already canonical: nonempty, at most <see cref="MaxKeys"/>, no
    /// <see langword="null"/>, strictly ascending (so distinct) and from one lineage. Persisted sets are checked, never
    /// repaired.
    /// </summary>
    internal static PlacementLockSet FromCanonical(IReadOnlyList<PlacementLockKey> keys, string paramName)
    {
        ArgumentNullException.ThrowIfNull(keys, paramName);
        PlacementLockKey[] copy = [.. keys];
        for (int i = 0; i < copy.Length; i++)
        {
            if (copy[i] is null)
            {
                throw new ArgumentException("A lock set cannot hold a null key.", paramName);
            }

            if (i > 0 && copy[i - 1].CompareTo(copy[i]) >= 0)
            {
                throw new ArgumentException("Lock keys must be distinct and in canonical order.", paramName);
            }
        }

        return Validated(copy, paramName);
    }

    /// <summary>Whether <paramref name="key"/> is a member, compared exactly, including its lineage.</summary>
    /// <param name="key">The key an operation needs.</param>
    /// <returns><see langword="true"/> when the set holds <paramref name="key"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public bool Covers(PlacementLockKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Array.BinarySearch(_keys, key) >= 0;
    }

    /// <summary>Returns the normalized union of this set and <paramref name="other"/>.</summary>
    /// <param name="other">The set to add.</param>
    /// <returns>The union.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="other"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The sets come from different identity-key lineages, or the union has more than <see cref="MaxKeys"/> keys.
    /// </exception>
    public PlacementLockSet Union(PlacementLockSet other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(KeyId, other.KeyId, StringComparison.Ordinal)
            ? Create(_keys.Concat(other._keys))
            : throw new ArgumentException("Lock sets from different identity-key lineages cannot be combined.", nameof(other));
    }

    /// <inheritdoc/>
    public bool Equals(PlacementLockSet? other) =>
        other is not null && (ReferenceEquals(this, other) || _keys.AsSpan().SequenceEqual(other._keys));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as PlacementLockSet);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = default(HashCode);
        foreach (PlacementLockKey key in _keys)
        {
            hash.Add(key);
        }

        return hash.ToHashCode();
    }

    /// <summary>Returns a description that reveals only the size and lineage.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"PlacementLockSet {{ Count = {_keys.Length}, KeyId = {KeyId} }}";

    private static PlacementLockSet Validated(PlacementLockKey[] canonical, string paramName)
    {
        if (canonical.Length == 0)
        {
            throw new ArgumentException("An empty lock set cannot authorize mutation.", paramName);
        }

        if (canonical.Length > MaxKeys)
        {
            throw new ArgumentException($"A lock set holds at most {MaxKeys} keys.", paramName);
        }

        string keyId = canonical[0].KeyId;
        return canonical.All(k => string.Equals(k.KeyId, keyId, StringComparison.Ordinal))
            ? new PlacementLockSet(canonical)
            : throw new ArgumentException("A lock set must come from one identity-key lineage.", paramName);
    }
}
