using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>Exact original dispatch identity. IDs identify a capability; they can never recreate it.</summary>
public sealed record DispatchScope(Guid ActivationId, Guid AdmissionId, Guid PermitId, Guid DispatchId)
{
    /// <summary>Gets the activation that authorized dispatch, retained across recovery.</summary>
    public Guid ActivationId { get; } = EvidenceGuard.Nonempty(ActivationId, nameof(ActivationId));

    /// <summary>Gets the original admission.</summary>
    public Guid AdmissionId { get; } = EvidenceGuard.Nonempty(AdmissionId, nameof(AdmissionId));

    /// <summary>Gets the identifier of the one-use permit, not the permit.</summary>
    public Guid PermitId { get; } = EvidenceGuard.Nonempty(PermitId, nameof(PermitId));

    /// <summary>Gets the exact dispatch, including the whole frozen transaction when applicable.</summary>
    public Guid DispatchId { get; } = EvidenceGuard.Nonempty(DispatchId, nameof(DispatchId));
}

/// <summary>Verified evidence references, not raw credentials. Only the fence can establish their truth.</summary>
public sealed class DispatchFenceProof
{
    /// <summary>Captures both halves of a successful fence. The provider verifies completeness and attribution.</summary>
    public DispatchFenceProof(DispatchScope scope, IReadOnlyList<string> localAcknowledgements, string backendDrainEvidence)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendDrainEvidence);
        Scope = scope;
        LocalAcknowledgements = Array.AsReadOnly(localAcknowledgements.ToArray());
        if (LocalAcknowledgements.Count == 0 || LocalAcknowledgements.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Local egress drain must be evidenced.", nameof(localAcknowledgements));
        }

        BackendDrainEvidence = backendDrainEvidence;
    }

    /// <summary>Gets the activation-qualified operation covered by both proofs.</summary>
    public DispatchScope Scope { get; }

    /// <summary>Gets the complete set of installed-and-zero acknowledgements or platform termination proofs.</summary>
    public IReadOnlyList<string> LocalAcknowledgements { get; }

    /// <summary>Gets separate proof of backend revocation and drain, including queued execution.</summary>
    public string BackendDrainEvidence { get; }
}

/// <summary>
/// Enforceable revocation plus drain for declaring holder loss, resolving Unknown or fixing a restore cut.
/// Recording Unknown needs no fence. Only original-holder certified late success can supply its own
/// operation-specific fence and drain for resolution. No implementation is supplied; production writes stay off.
/// </summary>
/// <remarks>
/// Only egress holds the mutation client and write credential. Register inflight[key, permit] BEFORE checking
/// the installed revocations, then write once. Deregister only after writing and receiving a response or after
/// connection teardown. Mid-write teardown is possibly sent: retain the barrier and record Unknown when due.
/// Installation prevents new sends, not execution of accepted work.
/// </remarks>
public interface IDispatchFence
{
    /// <summary>Installs revocation everywhere and waits for both local and backend drain.</summary>
    /// <remarks>
    /// Every live instance must acknowledge installation and zero inflight for the key under the activation GUID.
    /// Suspended, partitioned or unreachable instances do not count until acknowledged or platform-confirmed
    /// terminated. Lease expiry proves nothing. Cover new joiners with activation-bound admission preventing
    /// stale re-entry. Zero local requests after teardown or termination does not prove backend drain.
    /// Require authoritative backend quiescence or equivalent proof. Elapsed time is sufficient only with
    /// certified enforceable upper bounds on credential acceptance and all accepted execution including queues:
    /// old credentials cannot renew or be accepted and prior mutations cannot commit later. Identity rotation
    /// plus an unbounded timer, a deadline or an immediate pre-send check is insufficient.
    /// </remarks>
    /// <returns>Verified proof for this scope only. Without proof remain blocked (409/503), including on cancellation.</returns>
    /// <exception cref="PlacementUnavailableException">Revocation or either drain cannot be proved.</exception>
    Task<DispatchFenceProof> FenceAndDrainAsync(DispatchScope scope, CancellationToken cancellationToken = default);
}
