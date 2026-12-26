using System.Text.RegularExpressions;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A keyed, non-reversible lock identifier: the lock class and HMAC-SHA-256 of the canonical framed identity under the
/// one stable federation identity key. <see cref="Keyed"/> is the single persisted index key for heads, attempt keys,
/// operation identities and identity records, and <see cref="LockName"/> is the application lock name.
/// </summary>
/// <remarks>
/// <para>
/// Instances come from an <see cref="IPlacementKeyProtector"/>, or from <see cref="Parse"/> when reading persisted
/// evidence back. A well-formed shape does not prove provenance: a provider derives the identifier from the frozen
/// change, or verifies it against one, before it authorizes anything.
/// </para>
/// <para>
/// <see cref="KeyId"/> names the identity-key lineage, which every host and every activation in the recovery lineage
/// shares. It is authenticated inside the HMAC and is never key material. A mismatch with the configured lineage is a
/// configuration fault that fails closed; it is not a rotation mechanism. The format version is bound into the HMAC
/// purpose domain; evidence codecs persist <see cref="FormatVersion"/> next to the key ID.
/// </para>
/// <para>
/// Ordering is by <see cref="Class"/>, then ordinal <see cref="Keyed"/> (equivalently the digest bytes), then ordinal
/// <see cref="KeyId"/>. <see cref="ToString"/> reveals the class only.
/// </para>
/// </remarks>
public sealed partial record PlacementLockKey : IComparable<PlacementLockKey>
{
    /// <summary>The only identifier format version this build reads or writes.</summary>
    public const int FormatVersion = 1;

    internal PlacementLockKey(PlacementLockClass lockClass, string keyed, string keyId)
    {
        Class = Enum.IsDefined(lockClass) ? lockClass : throw new ArgumentOutOfRangeException(nameof(lockClass));
        ArgumentNullException.ThrowIfNull(keyed);
        Keyed = KeyedPattern().IsMatch(keyed)
            ? keyed
            : throw new ArgumentException("Must be 64 lowercase hex characters.", nameof(keyed));
        KeyId = ValidKeyId(keyId, nameof(keyId));
    }

    /// <summary>Gets the lock class, which leads the canonical order.</summary>
    public PlacementLockClass Class { get; }

    /// <summary>Gets the keyed digest as 64 lowercase hex characters.</summary>
    public string Keyed { get; }

    /// <summary>Gets the identity-key lineage that produced <see cref="Keyed"/>.</summary>
    public string KeyId { get; }

    /// <summary>Gets the application lock name, <c>{Class}:{Keyed}</c>.</summary>
    public string LockName => $"{Class}:{Keyed}";

    /// <summary>Reads back a persisted identifier; the shape is checked, provenance is not.</summary>
    /// <param name="formatVersion">The persisted format version; only <see cref="FormatVersion"/> is accepted.</param>
    /// <param name="lockClass">The persisted lock class.</param>
    /// <param name="keyed">The persisted keyed digest.</param>
    /// <param name="keyId">The persisted identity-key lineage.</param>
    /// <returns>The lock key.</returns>
    /// <exception cref="ArgumentException">A component is malformed or the version is unknown.</exception>
    public static PlacementLockKey Parse(int formatVersion, PlacementLockClass lockClass, string keyed, string keyId) =>
        formatVersion == FormatVersion
            ? new PlacementLockKey(lockClass, keyed, keyId)
            : throw new ArgumentException("Unknown identifier format version.", nameof(formatVersion));

    /// <summary>Compares in canonical lock order: class, then ordinal keyed digest, then ordinal key ID.</summary>
    /// <param name="other">The key to compare.</param>
    /// <returns>The relative canonical order; a null key sorts first.</returns>
    public int CompareTo(PlacementLockKey? other)
    {
        if (other is null)
        {
            return 1;
        }

        int order = Class.CompareTo(other.Class);
        if (order == 0)
        {
            order = string.CompareOrdinal(Keyed, other.Keyed);
        }

        return order != 0 ? order : string.CompareOrdinal(KeyId, other.KeyId);
    }

    /// <summary>Returns a description that reveals only the class.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"PlacementLockKey {{ Class = {Class} }}";

    /// <summary>Whether <paramref name="left"/> precedes <paramref name="right"/> in canonical order.</summary>
    public static bool operator <(PlacementLockKey? left, PlacementLockKey? right) => Compare(left, right) < 0;

    /// <summary>Whether <paramref name="left"/> precedes or equals <paramref name="right"/> in canonical order.</summary>
    public static bool operator <=(PlacementLockKey? left, PlacementLockKey? right) => Compare(left, right) <= 0;

    /// <summary>Whether <paramref name="left"/> follows <paramref name="right"/> in canonical order.</summary>
    public static bool operator >(PlacementLockKey? left, PlacementLockKey? right) => Compare(left, right) > 0;

    /// <summary>Whether <paramref name="left"/> follows or equals <paramref name="right"/> in canonical order.</summary>
    public static bool operator >=(PlacementLockKey? left, PlacementLockKey? right) => Compare(left, right) >= 0;

    /// <summary>Requires 1 to 64 characters of ASCII letters, digits, '.', '_' or '-'.</summary>
    internal static string ValidKeyId(string keyId, string name)
    {
        ArgumentNullException.ThrowIfNull(keyId, name);
        return KeyIdPattern().IsMatch(keyId)
            ? keyId
            : throw new ArgumentException("Must be 1 to 64 ASCII letters, digits, '.', '_' or '-'.", name);
    }

    private static int Compare(PlacementLockKey? left, PlacementLockKey? right) =>
        left is null ? (right is null ? 0 : -1) : left.CompareTo(right);

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyedPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyIdPattern();
}
