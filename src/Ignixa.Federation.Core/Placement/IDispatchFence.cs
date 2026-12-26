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
    internal DispatchFenceProof(DispatchScope scope, IReadOnlyList<string> localAcknowledgements, string backendDrainEvidence)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Scope = scope;
        LocalAcknowledgements = Array.AsReadOnly(localAcknowledgements
            .Select(hash => EvidenceGuard.Sha256Hex(hash, nameof(localAcknowledgements))).ToArray());
        if (LocalAcknowledgements.Count == 0)
        {
            throw new ArgumentException("Local egress drain must be evidenced.", nameof(localAcknowledgements));
        }

        BackendDrainEvidence = EvidenceGuard.Sha256Hex(backendDrainEvidence, nameof(backendDrainEvidence));
    }

    /// <summary>Gets the activation-qualified operation covered by both proofs.</summary>
    public DispatchScope Scope { get; }

    /// <summary>Gets content hashes of all durable installed-and-zero acknowledgements or termination proofs.</summary>
    public IReadOnlyList<string> LocalAcknowledgements { get; }

    /// <summary>Gets the durable backend revocation and drain record's content hash, including queued execution.</summary>
    public string BackendDrainEvidence { get; }
}

/// <summary>
/// Irreversible, activation-wide revocation and drain. Each digest identifies the authority's durable
/// evidence for this same old incarnation, not a list of dispatches discovered during recovery.
/// </summary>
public sealed class ActivationFenceProof
{
    internal ActivationFenceProof(Guid activationId, string sql, string writers, string egress, string backend)
    {
        ActivationId = EvidenceGuard.Nonempty(activationId, nameof(activationId));
        Sql = EvidenceGuard.Sha256Hex(sql, nameof(sql));
        Writers = EvidenceGuard.Sha256Hex(writers, nameof(writers));
        Egress = EvidenceGuard.Sha256Hex(egress, nameof(egress));
        Backend = EvidenceGuard.Sha256Hex(backend, nameof(backend));
    }

    /// <summary>Gets the old externally pinned SQL and dispatch activation.</summary>
    public Guid ActivationId { get; }

    /// <summary>Gets proof of SQL closure and transaction drain.</summary>
    public string Sql { get; }

    /// <summary>Gets proof of writer revocation and accepted Blob request drain.</summary>
    public string Writers { get; }

    /// <summary>Gets proof of all-instance egress revocation and local drain.</summary>
    public string Egress { get; }

    /// <summary>Gets proof of credential revocation and backend drain including queued execution.</summary>
    public string Backend { get; }
}

/// <summary>
/// Enforceable revocation plus drain for declaring holder loss, resolving Unknown or fixing a restore cut.
/// Recording Unknown needs no fence. In this contract version, resolving Unknown requires a fence verified via
/// <see cref="VerifyAsync"/>, except that original-holder certified late success supplies its own operation-specific
/// fence and drain. A later contract version may add other certified resolution proofs. No implementation is
/// supplied; production writes stay off.
/// </summary>
/// <remarks>
/// Only egress holds the mutation client and write credential. Register inflight[key, permit] BEFORE checking
/// the installed revocations, then write once. Deregister only after writing and receiving a response or after
/// connection teardown. Mid-write teardown is possibly sent: retain the barrier and record Unknown when due.
/// Installation prevents new sends, not execution of accepted work.
/// <para>
/// Every proof and evidence constructor (<see cref="DispatchFenceProof"/>, <see cref="ActivationFenceProof"/>,
/// <see cref="CompletionProof"/>, <see cref="LateAppliedProof"/>, <see cref="ClaimAuthorization"/>,
/// <see cref="DispatchEvidence"/> and <see cref="WholeDispatchCertification"/>) stays internal, so code outside Core
/// cannot fabricate one. When the provider
/// assemblies exist, Core grants <c>InternalsVisibleTo</c> only to those named assemblies. There are no public
/// factories.
/// </para>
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

    /// <summary>
    /// Revalidate the durable records by digest, original scope, complete egress membership and backend
    /// quiescence against the fence authority. A well-formed reference is not evidence of drain.
    /// </summary>
    /// <remarks>
    /// A fence is irreversible for the whole operation, so its proof is not bound to one locked read and may outlive a
    /// reread or come from an earlier unit. Before <see cref="DispatchState.Resolve"/>, the resolving unit freshly locks
    /// and reads the <c>Unknown</c> row and calls this in that same unit; the proof's scope must match that row.
    /// </remarks>
    /// <exception cref="PlacementUnavailableException">Any required evidence cannot be authenticated.</exception>
    Task VerifyAsync(DispatchFenceProof proof, CancellationToken cancellationToken = default);

    /// <summary>Irreversibly close the entire old activation before fixing the recovery inventory.</summary>
    /// <remarks>
    /// Fence old SQL, all evidence writers and all dispatchers without enumerating known operations.
    /// Drain outstanding transactions and accepted Blob requests. Apply every egress and backend guarantee
    /// of <see cref="FenceAndDrainAsync"/> across the activation, including suspended, partitioned and joining
    /// instances, stale re-entry, credential renewal and accepted queued work. A GUID change, SQL revocation
    /// alone or a collection of per-operation proofs is insufficient. On uncertainty keep writes closed.
    /// </remarks>
    /// <exception cref="PlacementUnavailableException">Any part of the irreversible fence or drain is unproved.</exception>
    Task<ActivationFenceProof> FenceActivationAsync(Guid activationId, CancellationToken cancellationToken = default);
}
