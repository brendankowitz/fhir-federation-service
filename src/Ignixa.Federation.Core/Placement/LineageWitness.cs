using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// An observation of a shard's lineage marker. A required cross-check, never proof of continuity: it cannot detect a
/// rollback within a generation. A mismatch fails closed and is never repaired by rewriting the marker.
/// </summary>
/// <remarks>
/// <para>
/// Constructing a witness proves nothing: the register accepts witness evidence only from the authenticated,
/// primary-only observer and verifies it before recording <see cref="LineageRecoveryStep.WitnessVerified"/>,
/// refusing it unless <see cref="Marker"/> is the shard's registered current marker (same resource type, ordinally
/// equal canonical id) and <see cref="Observed"/> is exactly the advanced lineage.
/// </para>
/// <para>
/// A rollback within one generation leaves the marker and the generation unchanged, so it is excluded, not detected:
/// see the restore exclusion obligation on <see cref="IBackendLineageAuthority"/>.
/// </para>
/// <para>
/// Obligation, enforced later: the marker shares the backend's recovery boundary but is excluded at the source from
/// clinical reads, searches, totals, <c>_include</c>/<c>_revinclude</c> results, paging, history, exports,
/// subscriptions and feeds; filtering returned pages is not enough. A backend that cannot exclude it keeps the marker
/// in a separate control store co-restored with the shard, or fails certification.
/// </para>
/// </remarks>
public sealed record LineageWitness
{
    /// <summary>Creates an observation.</summary>
    /// <param name="marker">The observed marker's exact identity.</param>
    /// <param name="observed">The lineage the marker records.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The marker is not a canonical control-marker id or is on another shard.</exception>
    public LineageWitness(QualifiedIdentity marker, BackendLineage observed)
    {
        ArgumentNullException.ThrowIfNull(marker);
        ArgumentNullException.ThrowIfNull(observed);
        if (!ControlMarkerId.TryParse(marker.Id.Value, out _) || marker.ShardAlias != observed.Shard)
        {
            throw new ArgumentException("Expected a control marker on the observed shard.", nameof(marker));
        }

        Marker = marker;
        Observed = observed;
    }

    /// <summary>Gets the observed marker's exact identity.</summary>
    public QualifiedIdentity Marker { get; }

    /// <summary>Gets the lineage the marker records.</summary>
    public BackendLineage Observed { get; }

    /// <summary>
    /// Returns whether the observed lineage is exactly <paramref name="expected"/>; a consistency check that grants
    /// nothing.
    /// </summary>
    /// <param name="expected">The lineage the register holds.</param>
    /// <returns><see langword="true"/> only when shard, token and generation all match.</returns>
    /// <remarks>Checks the lineage only; the register also requires <see cref="Marker"/> to be the registered marker.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="expected"/> is <see langword="null"/>.</exception>
    public bool Confirms(BackendLineage expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return Observed == expected;
    }
}
