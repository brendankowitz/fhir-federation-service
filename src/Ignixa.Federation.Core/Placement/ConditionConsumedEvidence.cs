using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Recorded evidence that a conditional write's <c>If-Match</c> condition was consumed: the version it named is no
/// longer current at the identity. It is audit evidence only and settles nothing; no <see cref="DispatchState"/>
/// transition accepts it.
/// </summary>
/// <remarks>
/// A consumed condition shows that some write moved the version on, not that this dispatch did, nor that no copy of it
/// can still apply. A sealed class rather than a record, so its default <see cref="object.ToString"/> never reveals the
/// identity.
/// </remarks>
public sealed class ConditionConsumedEvidence
{
    internal ConditionConsumedEvidence(DispatchScope scope, QualifiedIdentity identity, string expectedVersion, string observationHash)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
        ArgumentNullException.ThrowIfNull(expectedVersion);
        ExpectedVersion = ShardWriteLocation.IsId(expectedVersion)
            ? expectedVersion
            : throw new ArgumentException("The If-Match version must be a FHIR id.", nameof(expectedVersion));
        ObservationHash = EvidenceGuard.Sha256Hex(observationHash, nameof(observationHash));
    }

    /// <summary>Gets the dispatch whose condition was consumed.</summary>
    internal DispatchScope Scope { get; }

    /// <summary>Gets the identity the condition named.</summary>
    internal QualifiedIdentity Identity { get; }

    /// <summary>Gets the version the <c>If-Match</c> named.</summary>
    internal string ExpectedVersion { get; }

    /// <summary>Gets the hash of the recorded read.</summary>
    internal string ObservationHash { get; }
}
