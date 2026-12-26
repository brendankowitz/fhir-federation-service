namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A canonical framed identity: the only input <see cref="IPlacementKeyProtector"/> accepts for an identity-bearing
/// identifier. Frames come only from <c>PlacementIdentityFrames</c>, which owns every persisted frame layout, so no
/// provider serializes an identity itself.
/// </summary>
/// <remarks>
/// Immutable and thread-safe. Two frames are equal when they have the same kind and the same bytes. A frame encodes
/// identity values, which can name a patient's resource, so the bytes are not public and <see cref="ToString"/>
/// reveals only the kind.
/// </remarks>
public sealed class PlacementFrame : IEquatable<PlacementFrame>
{
    private readonly byte[] _bytes;

    /// <summary>Wraps frame bytes that <c>PlacementIdentityFrames</c> has just built; the array is not copied.</summary>
    /// <param name="kind">The frame kind.</param>
    /// <param name="bytes">The nonempty frame bytes, owned by the new frame.</param>
    internal PlacementFrame(PlacementFrameKind kind, byte[] bytes)
    {
        Kind = kind;
        _bytes = bytes;
    }

    /// <summary>Gets which canonical framed identity this is.</summary>
    internal PlacementFrameKind Kind { get; }

    /// <summary>Gets the frame bytes, the exact input to the keyed derivation.</summary>
    internal ReadOnlySpan<byte> Bytes => _bytes;

    /// <inheritdoc/>
    public bool Equals(PlacementFrame? other) =>
        other is not null && Kind == other.Kind && _bytes.AsSpan().SequenceEqual(other._bytes);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as PlacementFrame);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = default(HashCode);
        hash.Add(Kind);
        hash.AddBytes(_bytes);
        return hash.ToHashCode();
    }

    /// <summary>Returns a redacted description that reveals only the kind.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"PlacementFrame {{ Kind = {Kind} }}";
}
