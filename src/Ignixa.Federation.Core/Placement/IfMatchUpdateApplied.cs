using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Monotonic proof that a conditional update applied: a read shows the successor of the <c>If-Match</c> version at the
/// update's target, attributed to this dispatch. It needs <see cref="WriteCapability.MonotonicIfMatchUpdateApplied"/>
/// certified.
/// </summary>
/// <remarks>
/// The successor is identified by recorded evidence, never by version arithmetic, and a <c>412</c> is never an input:
/// a stale <c>If-Match</c> says nothing about whether another copy applied. A sealed class rather than a record, so
/// its default <see cref="object.ToString"/> never reveals the target.
/// </remarks>
public sealed class IfMatchUpdateApplied : MonotonicDispatchProof
{
    internal IfMatchUpdateApplied(
        DispatchScope scope,
        BackendLineage lineage,
        string profilePin,
        string observationHash,
        QualifiedIdentity target,
        string expectedVersion,
        string successorEvidenceHash,
        string attributionHash)
        : base(scope, lineage, profilePin, observationHash)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
        ArgumentNullException.ThrowIfNull(expectedVersion);
        ExpectedVersion = ShardWriteLocation.IsId(expectedVersion)
            ? expectedVersion
            : throw new ArgumentException("The If-Match version must be a FHIR id.", nameof(expectedVersion));
        SuccessorEvidenceHash = EvidenceGuard.Sha256Hex(successorEvidenceHash, nameof(successorEvidenceHash));
        AttributionHash = EvidenceGuard.Sha256Hex(attributionHash, nameof(attributionHash));
    }

    /// <summary>Gets the updated identity; one of the dispatch's bound identities.</summary>
    internal QualifiedIdentity Target { get; }

    /// <summary>Gets the version the update's <c>If-Match</c> named.</summary>
    internal string ExpectedVersion { get; }

    /// <summary>Gets the hash of the evidence identifying the successor version.</summary>
    internal string SuccessorEvidenceHash { get; }

    /// <summary>Gets the hash of the evidence attributing the successor to this dispatch.</summary>
    internal string AttributionHash { get; }

    internal override MonotonicVariant Variant => MonotonicVariant.IfMatchUpdateApplied;

    internal override WriteCapability RequiredCapability => WriteCapability.MonotonicIfMatchUpdateApplied;

    /// <summary>
    /// Gets whether <paramref name="binding"/> is a single conditional update of <see cref="Target"/>: its only identity,
    /// with no sentinel, as a create target would have.
    /// </summary>
    /// <remarks>
    /// The binding does not record each identity's interaction, so one update's successor says nothing about any other
    /// bound identity: in a transaction a sibling entry may be a delete (indeterminate without a certified
    /// <see cref="WriteCapability.Delete"/>) or another update that never applied. A multi-identity binding therefore
    /// needs a proof of every frozen entry's effect (<see cref="WriteCapability.MonotonicTransactionApplied"/>), never
    /// this one.
    /// </remarks>
    internal override bool IsWithin(AdmissionBinding binding) =>
        binding.Identities.Count == 1 && binding.Identities.Contains(Target) && !binding.Sentinels.ContainsKey(Target);
}
