using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A shard's lineage-register history from its establishment to the head: one reading per log entry, in sequence
/// order. Recovery verifies every applicable pin and sealed receipt against it.
/// </summary>
/// <remarks>
/// <para>
/// The value checks the history's shape only: sequences run 1, 2, … without a gap; every entry names the same shard and
/// lineage token; the first entry, the establishment, is at generation 1; and each entry's generation equals its
/// predecessor's or exceeds it by exactly one. Consecutive generations start at least four entries apart.
/// Authenticating the chain (each entry's hash covers its predecessor's,
/// from the genesis-bound establishment) is <see cref="IBackendLineageAuthority"/>'s job; constructing a history proves
/// nothing.
/// </para>
/// <para>
/// A hash chain cannot detect a cleanly truncated suffix without a surviving witness: a history that lost its tail is
/// still a valid chain. Only a surviving witness, a sealed receipt or pin recording a later position, reveals the
/// loss: its position lies beyond the head, so it does not occur on the history and recovery stays closed. So does one
/// at a sequence the history holds with another hash or lineage, whatever the head's sequence.
/// </para>
/// <para>
/// Each witness is checked with the overload matching what it records. A Live pin records a reading, lineage and
/// position, so it uses <see cref="Contains(LineageReading)"/>. For a <see cref="RestoreBinding"/>,
/// <see cref="MarkerRegistration"/> or <see cref="RecoveryReceipt"/>, check the receipt's shard and use
/// <see cref="Contains(RegisterPosition)"/> with its position.
/// </para>
/// </remarks>
public sealed class LineageHistory
{
    /// <summary>Creates a history value.</summary>
    /// <param name="entries">One reading per log entry, from sequence 1 to the head, in order.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> or an entry is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="entries"/> is empty; a sequence is out of order or missing; an entry names another shard or
    /// lineage token; the first entry is not at generation 1; or a generation decreases, skips or advances too soon.
    /// </exception>
    public LineageHistory(IReadOnlyList<LineageReading> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            throw new ArgumentException("A history starts at the shard's establishment.", nameof(entries));
        }

        LineageReading[] copy = [.. entries];
        BackendLineage origin = (copy[0] ?? throw new ArgumentNullException(nameof(entries), "An entry is null.")).Lineage;
        int generationStart = 0;
        for (int index = 0; index < copy.Length; index++)
        {
            LineageReading entry = copy[index] ?? throw new ArgumentNullException(nameof(entries), "An entry is null.");
            if (entry.Position.Sequence != index + 1)
            {
                throw new ArgumentException("Expected sequences 1, 2, … without a gap.", nameof(entries));
            }

            if (entry.Lineage.Shard != origin.Shard || entry.Lineage.LineageToken != origin.LineageToken)
            {
                throw new ArgumentException("Every entry must name one shard and lineage token.", nameof(entries));
            }

            long generation = copy[generationStart].Lineage.Generation;
            if (entry.Lineage.Generation == generation)
            {
                continue;
            }

            if (entry.Lineage.Generation != generation + 1)
            {
                throw new ArgumentException("A generation never decreases or skips.", nameof(entries));
            }

            if (index - generationStart < RegisterPosition.EntriesPerAdvance)
            {
                throw new ArgumentException("Each generation advance needs four entries of its own.", nameof(entries));
            }

            generationStart = index;
        }

        Entries = Array.AsReadOnly(copy);
    }

    /// <summary>Gets the shard the history belongs to.</summary>
    public ShardAlias Shard => Entries[0].Lineage.Shard;

    /// <summary>Gets one reading per log entry, from sequence 1 to the head, in order.</summary>
    public IReadOnlyList<LineageReading> Entries { get; }

    /// <summary>Gets the reading at the history's last entry.</summary>
    public LineageReading Head => Entries[^1];

    /// <summary>
    /// Returns whether <paramref name="witnessed"/>, an earlier reading such as a Live pin, occurs on this history: the
    /// entry at its sequence has exactly its hash and lineage. A greater head sequence alone never satisfies this.
    /// </summary>
    /// <param name="witnessed">The earlier witnessed reading.</param>
    /// <returns>
    /// <see langword="true"/> only when the history holds an entry equal to <paramref name="witnessed"/>; a reading
    /// beyond the head, or at a held sequence with another hash or lineage, returns <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="witnessed"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="witnessed"/> names another shard: the two are incomparable.</exception>
    public bool Contains(LineageReading witnessed)
    {
        ArgumentNullException.ThrowIfNull(witnessed);
        if (witnessed.Lineage.Shard != Shard)
        {
            throw new ArgumentException("A reading of another shard is incomparable.", nameof(witnessed));
        }

        long sequence = witnessed.Position.Sequence;
        return sequence <= Entries.Count && Entries[(int)(sequence - 1)] == witnessed;
    }

    /// <summary>
    /// Returns whether <paramref name="witnessed"/>, an earlier receipt's register position, occurs on this history:
    /// the entry at its sequence has exactly its hash. A greater head sequence alone never satisfies this.
    /// </summary>
    /// <param name="witnessed">
    /// The earlier witnessed position, taken from a receipt the caller holds for this history's shard: a
    /// <see cref="RestoreBinding.Position"/>, a <see cref="MarkerRegistration.Position"/> or a <see cref="RecoveryReceipt.Position"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> only when the history holds an entry at <paramref name="witnessed"/>; a position beyond the
    /// head, or at a held sequence with another hash, returns <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// The sequence and the entry hash decide this, because the entry hash covers the entry's content and its
    /// predecessor's hash. A position names no shard, so the caller checks that the receipt it came from names this
    /// history's <see cref="Shard"/> (for example, <see cref="MarkerRegistration.Shard"/>).
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="witnessed"/> is <see langword="null"/>.</exception>
    public bool Contains(RegisterPosition witnessed)
    {
        ArgumentNullException.ThrowIfNull(witnessed);
        long sequence = witnessed.Sequence;
        return sequence <= Entries.Count && Entries[(int)(sequence - 1)].Position == witnessed;
    }
}
