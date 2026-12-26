using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>A catalog position in one externally issued activation. There is no cross-activation order.</summary>
public sealed record ActivationVersion
{
    /// <summary>Creates a position, including the initial zero baseline.</summary>
    public ActivationVersion(Guid activationId, long version)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        ActivationId = activationId != Guid.Empty ? activationId : throw new ArgumentException("Empty activation.", nameof(activationId));
        Version = version;
    }

    /// <summary>Gets the incarnation qualifying this position.</summary>
    public Guid ActivationId { get; }

    /// <summary>Gets the position within this activation only.</summary>
    public long Version { get; }

    /// <summary>Checks token generation before any use; callers must still check their cursor and freshness rules.</summary>
    public bool AcceptsToken(ActivationVersion token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return token.ActivationId == ActivationId;
    }

    /// <summary>Orders positions within this activation, throwing for an incomparable generation.</summary>
    public int CompareWithinActivation(ActivationVersion other)
    {
        if (!AcceptsToken(other))
        {
            throw new InvalidOperationException("Incomparable activations.");
        }

        return Version.CompareTo(other.Version);
    }
}

/// <summary>A contiguous published prefix. A SQL snapshot position cannot initialize or advance it.</summary>
public sealed record PublishedWatermark
{
    private PublishedWatermark(Guid activationId, long version) => Position = new ActivationVersion(activationId, version);

    /// <summary>Gets the comparable position, without a conversion in the reverse direction.</summary>
    public ActivationVersion Position { get; }

    /// <summary>Starts at zero in the verified genesis activation.</summary>
    public static PublishedWatermark Genesis(Guid activationId) => new(activationId, 0);

    /// <summary>Preserves fully accounted H under a fresh activation after successful fenced reconciliation.</summary>
    internal PublishedWatermark Restore(Guid newActivationId) =>
        newActivationId != Position.ActivationId
            ? new PublishedWatermark(newActivationId, Position.Version)
            : throw new InvalidOperationException("Restore requires a new activation.");

    /// <summary>
    /// Extends a published prefix by one fully verified seal range. Refuses gaps, overlap and old activations.
    /// The provider must authenticate the seal, membership and dependencies before advancing.
    /// </summary>
    public PublishedWatermark Advance(SealReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        VersionRange range = receipt.Seal.Range;
        if (range.ActivationId != Position.ActivationId)
        {
            throw new InvalidOperationException("Incomparable activations.");
        }

        if (range.Last is not long last)
        {
            return this;
        }

        return range.First - 1 == Position.Version
            ? new PublishedWatermark(Position.ActivationId, last)
            : throw new InvalidOperationException("Range does not immediately follow the verified prefix.");
    }
}

/// <summary>A contiguous committed interval, explicitly empty for a ledger-only unit.</summary>
public sealed record VersionRange
{
    private VersionRange(Guid activationId)
    {
        ActivationId = activationId != Guid.Empty ? activationId : throw new ArgumentException("Empty activation.", nameof(activationId));
    }

    /// <summary>Creates a nonempty interval of effective catalog changes.</summary>
    public VersionRange(Guid activationId, long first, int count)
        : this(activationId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(first);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        First = first;
        Count = count;
        Last = checked(first + (count - 1));
    }

    /// <summary>Represents no allocated versions, not a claim on a counter value.</summary>
    public static VersionRange Empty(Guid activationId) => new(activationId);

    /// <summary>Gets the activation even for an empty range.</summary>
    public Guid ActivationId { get; }

    /// <summary>Gets the first version, absent for a ledger-only unit.</summary>
    public long? First { get; }

    /// <summary>Gets the last version, absent for a ledger-only unit.</summary>
    public long? Last { get; }

    /// <summary>Gets the number of mapped catalog members.</summary>
    public int Count { get; }
}
