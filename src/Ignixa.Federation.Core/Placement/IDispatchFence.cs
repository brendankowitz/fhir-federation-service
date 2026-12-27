using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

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

/// <summary>
/// A completed dispatch fence: its procedure, every snapshot member's acknowledgement or termination, and the backend
/// drain. Evidence references, not raw credentials; only <see cref="IDispatchFence.VerifyAsync"/> establishes their
/// truth.
/// </summary>
/// <remarks>
/// Construction checks only that the references are complete for the procedure: every snapshot member is either
/// terminated, or acknowledged the fence once on each fenced shard by installing the epoch one above that shard's prior
/// epoch, and never both. Each acknowledgement and termination is otherwise as unproven as when it was built;
/// <see cref="IDispatchFence.VerifyAsync"/> reverifies every reference before the proof may resolve anything.
/// </remarks>
public sealed class DispatchFenceProof
{
    internal DispatchFenceProof(
        FenceProcedure procedure,
        IReadOnlyList<EgressAcknowledgement> acknowledgements,
        IReadOnlyList<TerminationEvidence> terminations,
        string backendDrainHash)
    {
        ArgumentNullException.ThrowIfNull(procedure);
        ArgumentNullException.ThrowIfNull(acknowledgements);
        ArgumentNullException.ThrowIfNull(terminations);
        EgressAcknowledgement[] acks = [.. acknowledgements];
        TerminationEvidence[] ends = [.. terminations];
        var terminated = new HashSet<ProcessIncarnation>();
        foreach (TerminationEvidence end in ends)
        {
            if (end is null || !procedure.MembershipSnapshot.Contains(end.Incarnation) || !terminated.Add(end.Incarnation))
            {
                throw new ArgumentException("Expected each termination for a distinct snapshot member.", nameof(terminations));
            }
        }

        var acknowledged = new HashSet<(ProcessIncarnation Member, ShardAlias Shard)>();
        foreach (EgressAcknowledgement ack in acks)
        {
            if (ack is null || ack.FenceId != procedure.FenceId)
            {
                throw new ArgumentException("Expected every acknowledgement for this fence.", nameof(acknowledgements));
            }

            if (!procedure.Prior.Any(prior => prior.Shard == ack.Installed.Shard && prior.Value == ack.Installed.Value - 1))
            {
                throw new ArgumentException(
                    "Expected every acknowledgement to install the epoch above a fenced shard's prior.", nameof(acknowledgements));
            }

            if (!procedure.MembershipSnapshot.Contains(ack.Incarnation) || terminated.Contains(ack.Incarnation)
                || !acknowledged.Add((ack.Incarnation, ack.Installed.Shard)))
            {
                throw new ArgumentException(
                    "Expected each acknowledgement from an unterminated snapshot member, once per fenced shard.",
                    nameof(acknowledgements));
            }
        }

        if (procedure.MembershipSnapshot.Any(member => !terminated.Contains(member)
            && procedure.Prior.Any(prior => !acknowledged.Contains((member, prior.Shard)))))
        {
            throw new ArgumentException(
                "Expected every snapshot member terminated or acknowledged on every fenced shard.", nameof(acknowledgements));
        }

        Procedure = procedure;
        Acknowledgements = Array.AsReadOnly(acks);
        Terminations = Array.AsReadOnly(ends);
        BackendDrainHash = EvidenceGuard.Sha256Hex(backendDrainHash, nameof(backendDrainHash));
    }

    /// <summary>Gets the fence procedure the proof completes.</summary>
    public FenceProcedure Procedure { get; }

    /// <summary>Gets the acknowledgements, one per unterminated snapshot member and fenced shard.</summary>
    public IReadOnlyList<EgressAcknowledgement> Acknowledgements { get; }

    /// <summary>Gets the termination evidence, one per snapshot member that did not acknowledge.</summary>
    public IReadOnlyList<TerminationEvidence> Terminations { get; }

    /// <summary>Gets the durable backend revocation and drain record's content hash, including queued execution.</summary>
    public string BackendDrainHash { get; }

    /// <summary>
    /// Whether the fence closes <paramref name="state"/>'s dispatch: the state has a sealed authority under the
    /// procedure's activation whose epoch is on a fenced shard at or below that shard's prior epoch.
    /// </summary>
    /// <param name="state">The locked dispatch row.</param>
    /// <returns><see langword="true"/> when the fence covers the dispatch; otherwise <see langword="false"/>.</returns>
    internal bool Covers(DispatchState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Authority is { } authority
            && authority.Scope.ActivationId == Procedure.ActivationId
            && Procedure.Prior.Any(prior => prior.Shard == authority.Shard && authority.Epoch <= prior);
    }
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
/// Recording Unknown needs no fence. Resolving Unknown needs one certified basis: a fence verified via
/// <see cref="VerifyAsync"/>; a monotonic proof under a certified write capability on the authorized backend lineage;
/// or the original holder's NotSent or certified late success, each of which supplies its own operation-specific
/// evidence. No implementation is supplied; production writes stay off.
/// </summary>
/// <remarks>
/// Only egress holds the mutation client and write credential. Under the send-registry lock, register
/// inflight[key, permit] BEFORE checking the installed fence state (a closed shard, or a permit epoch that is not the
/// installed one), so an installation either precedes the check or waits for the registration; then write once.
/// The installed epoch is in memory and never decreases: change it only under the same lock, install a fence's epoch,
/// closed, only when it is higher than the installed one, open a shard only for a reopen or fence-record read at the
/// installed epoch, and ignore stale or repeated messages. A starting or joining process stays closed until its first
/// read of each shard's fence record latest committed after its join; after that, a reopen or a read opens the shard by
/// the same rules, and a read that installs a higher epoch installs it closed unless it shows the shard open there.
/// An acknowledgement reports the epoch actually installed, so a stale fence message is never acknowledged as if it
/// had taken effect.
/// Deregister only after writing and receiving a response or after connection teardown. Mid-write teardown is
/// possibly sent: retain the barrier and record Unknown when due. Installation prevents new sends, not execution of
/// accepted work.
/// <para>
/// Every proof and evidence constructor (<see cref="DispatchFenceProof"/>, <see cref="ActivationFenceProof"/>,
/// <see cref="CompletionProof"/>, <see cref="LateAppliedProof"/>, <see cref="NotSentProof"/>,
/// <see cref="MonotonicDispatchProof"/>, <see cref="IfMatchUpdateApplied"/>, <see cref="ConditionConsumedEvidence"/>,
/// <see cref="ClaimAuthorization"/> and <see cref="DispatchEvidence"/>) stays internal, so code outside Core
/// cannot fabricate one. <see cref="WholeDispatchCertification"/> has only a private constructor: it is built from a
/// <see cref="NotSentProof"/> or from a <see cref="DispatchFenceProof"/> that covers the dispatch. When the provider
/// assemblies exist, Core grants <c>InternalsVisibleTo</c> only to those named assemblies. There are no public
/// factories.
/// </para>
/// </remarks>
public interface IDispatchFence
{
    /// <summary>
    /// Completes a persisted fence procedure: waits for every snapshot member's acknowledgement on each fenced shard or
    /// its termination evidence, then for backend drain.
    /// </summary>
    /// <remarks>
    /// The procedure was persisted when its shards were closed and their epochs advanced, so this may resume after a
    /// coordinator crash; no SQL lock is held while it waits. An Unknown dispatch does not start a fence on its own:
    /// unresolved dispatches on a shard are batched into a scheduled fence, and every dispatch the fence covers is still
    /// classified individually. The proof covers those dispatches soundly only because the membership provider refuses
    /// dispatch authorization unless the permit's incarnation is a joined member of the activation, and a member is
    /// removed only after its termination evidence is verified, under exclusive membership: every holder of a covered
    /// permit is then in the snapshot or already removed on verified termination. That egress sends only while joined
    /// is a local guard on the send path, not part of this argument. Suspended, partitioned or unreachable members do
    /// not count until they acknowledge or their termination is verified on the platform. Lease or heartbeat expiry is
    /// never termination. Joiners stay closed until they have installed the current epochs, so they cannot hold an
    /// older permit.
    /// Zero local requests after teardown or termination does not prove backend drain.
    /// Require authoritative backend quiescence or equivalent proof. Elapsed time is sufficient only with
    /// certified enforceable upper bounds on credential acceptance and all accepted execution including queues:
    /// old credentials cannot renew or be accepted and prior mutations cannot commit later. Identity rotation
    /// plus an unbounded timer, a deadline or an immediate pre-send check is insufficient.
    /// </remarks>
    /// <param name="procedure">The persisted fence procedure to complete.</param>
    /// <param name="cancellationToken">Cancels the wait; the shards stay closed.</param>
    /// <returns>
    /// Verified proof for this procedure only. Without proof the shards stay closed and writes remain blocked
    /// (409/503), including on cancellation. Returning the proof reopens nothing: each shard reopens only in its own
    /// unit once the proof is verified and sealed, and only while it is still closed by this procedure.
    /// </returns>
    /// <exception cref="PlacementUnavailableException">
    /// Any member's acknowledgement or termination, or the backend drain, cannot be proved. No implementation may
    /// return a proof it has not established.
    /// </exception>
    Task<DispatchFenceProof> FenceAndDrainAsync(FenceProcedure procedure, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revalidate the proof against the fence authority: the persisted procedure, its membership snapshot, each durable
    /// acknowledgement and termination record by content hash, and backend quiescence. A well-formed reference is not
    /// evidence of drain.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A fence is irreversible for every dispatch it covers, so its proof is not bound to one locked read and may outlive
    /// a reread or come from an earlier unit. Before <see cref="DispatchState.Resolve(DispatchFenceProof, DispatchEvidence)"/>, the resolving unit freshly locks
    /// and reads the <c>Unknown</c> row and calls this in that same unit; <see cref="DispatchState.Resolve(DispatchFenceProof, DispatchEvidence)"/> then
    /// refuses a proof that does not cover that row.
    /// </para>
    /// <para>
    /// Before it accepts a proof, <c>VerifyAsync</c> requires the fence's initiating control attempt to be settled and
    /// its seal verified: pending membership under each fenced shard's dispatch-epoch control key, read latest
    /// committed, is settled as authorization settles it. A resolution records that sealed initiation attempt as one of
    /// its evidence dependencies. A proof whose initiation is not sealed is refused, never accepted on the persisted
    /// procedure alone.
    /// </para>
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
