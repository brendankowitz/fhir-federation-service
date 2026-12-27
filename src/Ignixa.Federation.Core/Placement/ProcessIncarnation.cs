using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One start of one gateway process: a fresh value each time the process starts, so a restarted process is never
/// mistaken for the one that held a permit or joined the egress membership before it.
/// </summary>
/// <remarks>
/// It names a process lifetime and proves nothing about liveness or termination. A process creates its incarnation
/// once, with <see cref="New"/>, at start; persisted values are read back through the constructor.
/// </remarks>
public sealed record ProcessIncarnation
{
    /// <summary>Creates an incarnation value, for example one read back from a persisted record.</summary>
    /// <param name="value">The incarnation identifier.</param>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see cref="Guid.Empty"/>.</exception>
    public ProcessIncarnation(Guid value) => Value = EvidenceGuard.Nonempty(value, nameof(value));

    /// <summary>Gets the incarnation identifier; never <see cref="Guid.Empty"/>.</summary>
    public Guid Value { get; }

    /// <summary>Creates a fresh incarnation for a process that is starting.</summary>
    /// <returns>A new incarnation.</returns>
    public static ProcessIncarnation New() => new(Guid.NewGuid());
}
