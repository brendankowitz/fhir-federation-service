namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A shard's register lineage together with the position of the log entry it was read at: what
/// <see cref="IBackendLineageAuthority.CurrentAsync"/> returns, and what a lineage pin records.
/// </summary>
/// <remarks>
/// An ordinary lineage-dependent decision compares its bounded in-unit reading with the shard's Live pin by equality
/// of all four parts (token, generation, sequence and entry hash); any difference refuses the decision. Constructing a
/// reading proves nothing; only the register makes it authoritative.
/// </remarks>
public sealed record LineageReading
{
    /// <summary>Creates a reading value.</summary>
    /// <param name="lineage">The shard's lineage as of the entry.</param>
    /// <param name="position">The entry's position in the shard's log.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The position leaves fewer than four entries per generation advance after establishment.
    /// </exception>
    public LineageReading(BackendLineage lineage, RegisterPosition position)
    {
        ArgumentNullException.ThrowIfNull(lineage);
        ArgumentNullException.ThrowIfNull(position);
        if (!position.HasRoomFor(lineage.Generation, firstGenerationMinimum: 1))
        {
            throw new ArgumentException("The position leaves too few entries for the lineage's advances.", nameof(position));
        }

        Lineage = lineage;
        Position = position;
    }

    /// <summary>Gets the shard's lineage as of the entry.</summary>
    public BackendLineage Lineage { get; }

    /// <summary>Gets the entry's position in the shard's log.</summary>
    public RegisterPosition Position { get; }
}
