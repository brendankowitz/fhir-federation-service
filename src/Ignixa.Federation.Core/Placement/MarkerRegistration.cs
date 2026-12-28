using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The register's receipt for a marker registration. An identical replay returns the original marker and position,
/// even after retirement. The receipt does not establish that the marker is still current.
/// </summary>
public sealed class MarkerRegistration : IEquatable<MarkerRegistration>
{
    /// <summary>Creates a marker registration receipt.</summary>
    /// <param name="shard">The shard whose log contains the position.</param>
    /// <param name="marker">The marker registered by the entry.</param>
    /// <param name="position">The position of the registration in that log.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The marker belongs to another shard or the position cannot follow establishment or the marker's generation advance.
    /// </exception>
    public MarkerRegistration(ShardAlias shard, RegisteredMarker marker, RegisterPosition position)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentNullException.ThrowIfNull(marker);
        ArgumentNullException.ThrowIfNull(position);
        if (marker.Lineage.Shard != shard)
        {
            throw new ArgumentException("The marker must belong to the log's shard.", nameof(marker));
        }

        if (!position.HasRoomFor(marker.Lineage.Generation, firstGenerationMinimum: 2))
        {
            throw new ArgumentException("Registration follows establishment or the generation advance.", nameof(position));
        }

        Marker = marker;
        Position = position;
    }

    /// <summary>Gets the shard whose log holds the registration.</summary>
    public ShardAlias Shard => Marker.Lineage.Shard;

    /// <summary>Gets the marker as registered.</summary>
    public RegisteredMarker Marker { get; }

    /// <summary>Gets the position of the registration in the shard's log.</summary>
    public RegisterPosition Position { get; }

    /// <inheritdoc/>
    public bool Equals(MarkerRegistration? other) => other is not null && Marker == other.Marker && Position == other.Position;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as MarkerRegistration);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Marker, Position);
}
