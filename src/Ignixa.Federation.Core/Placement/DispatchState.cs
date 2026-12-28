using System.Collections.Frozen;
using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>Sealed admission binding, shared unchanged by every continuation and outcome.</summary>
public sealed class AdmissionBinding
{
    /// <summary>Freezes the original single-shard identity set before admission, including every transaction entry.</summary>
    /// <param name="ledgerKey">The ledger lookup L.</param>
    /// <param name="admissionId">The sealed admission ID.</param>
    /// <param name="fingerprint">The keyed request fingerprint.</param>
    /// <param name="target">The pinned target and epoch.</param>
    /// <param name="interaction">
    /// The top-level interaction the admission dispatches, frozen with the binding. It fixes the binding's shape:
    /// <see cref="DispatchInteraction.Update"/> and <see cref="DispatchInteraction.Delete"/> bind exactly one identity
    /// and no sentinel; <see cref="DispatchInteraction.Create"/> binds exactly one identity and its sentinel;
    /// <see cref="DispatchInteraction.Transaction"/> binds one or more entries, even when it holds a single update.
    /// <see cref="DispatchInteraction.Update"/> means an update that cannot create: an upsert, which could create, is
    /// never an <see cref="DispatchInteraction.Update"/> binding (V1 rejects upserts).
    /// </param>
    /// <param name="identities">
    /// Every exact identity the admission mutates, each listed once and all on the target shard. A repeat is refused, not
    /// collapsed: the identity count is what a single-identity proof such as <see cref="IfMatchUpdateApplied"/> relies on.
    /// </param>
    /// <param name="sentinels">
    /// The sentinel frozen for each create entry, keyed by the entry's target in <paramref name="identities"/>;
    /// <see langword="null"/> or empty when the admission has no create entry. The binding does not know which entries
    /// of a transaction are creates, so it cannot tell that one lacks its sentinel; dispatch corroboration, which knows
    /// each entry's interaction, refuses a create without one.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="interaction"/> is not a defined interaction.</exception>
    /// <exception cref="ArgumentException">
    /// The identities are empty, not distinct, span another shard or include a reserved control id; a sentinel is
    /// <see langword="null"/>, keyed by an identity that is not bound, or shared by two targets; or the identities and
    /// sentinels do not have the shape <paramref name="interaction"/> requires.
    /// </exception>
    public AdmissionBinding(
        string ledgerKey,
        Guid admissionId,
        string fingerprint,
        Target target,
        DispatchInteraction interaction,
        IReadOnlyList<QualifiedIdentity> identities,
        IReadOnlyDictionary<QualifiedIdentity, SentinelId>? sentinels = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(identities);
        if (!Enum.IsDefined(interaction))
        {
            throw new ArgumentOutOfRangeException(nameof(interaction), "Expected a defined dispatch interaction.");
        }

        LedgerKey = EvidenceGuard.Sha256Hex(ledgerKey, nameof(ledgerKey));
        AdmissionId = EvidenceGuard.Nonempty(admissionId, nameof(admissionId));
        Fingerprint = EvidenceGuard.Sha256Hex(fingerprint, nameof(fingerprint));
        Target = target;
        Interaction = interaction;
        Identities = identities.ToFrozenSet();
        if (Identities.Count == 0 || Identities.Any(id => id is null || id.ShardAlias != target.ShardAlias))
        {
            throw new ArgumentException("Expected exact identities on one target shard.", nameof(identities));
        }

        if (Identities.Count != identities.Count)
        {
            throw new ArgumentException("Expected distinct identities.", nameof(identities));
        }

        // Every sentinel is in the reserved namespace, so this also keeps the sentinels disjoint from the identities.
        if (Identities.Any(id => ReservedIdNamespace.IsReserved(id.Id)))
        {
            throw new ArgumentException("Expected no identity in the reserved control namespace.", nameof(identities));
        }

        Sentinels = (sentinels ?? FrozenDictionary<QualifiedIdentity, SentinelId>.Empty).ToFrozenDictionary();
        if (Sentinels.Any(pair => pair.Value is null || !Identities.Contains(pair.Key)))
        {
            throw new ArgumentException("Expected each sentinel to be non-null and keyed by a bound identity.", nameof(sentinels));
        }

        if (Sentinels.Values.Distinct().Count() != Sentinels.Count)
        {
            throw new ArgumentException("Expected a distinct sentinel for each create target.", nameof(sentinels));
        }

        bool shaped = interaction switch
        {
            DispatchInteraction.Update or DispatchInteraction.Delete => Identities.Count == 1 && Sentinels.Count == 0,
            DispatchInteraction.Create => Identities.Count == 1 && Sentinels.Count == 1,
            _ => true,
        };
        if (!shaped)
        {
            // Name what failed: with exactly one identity bound, only the sentinel count can be wrong.
            throw new ArgumentException(
                "Expected one identity and no sentinel for an update or delete, or one identity and its sentinel for a create.",
                Identities.Count == 1 ? nameof(sentinels) : nameof(identities));
        }
    }

    /// <summary>
    /// Gets the ledger lookup L from <see cref="IPlacementKeyProtector.ProtectLedgerLookup"/>, never the raw caller key.
    /// The <see cref="PlacementLockClass.Ledger"/> applock over the same frame is a separate derivation.
    /// </summary>
    public string LedgerKey { get; }

    /// <summary>Gets the original sealed admission ID.</summary>
    public Guid AdmissionId { get; }

    /// <summary>Gets the keyed fingerprint before substitutions, from <see cref="IPlacementKeyProtector.ProtectFingerprint"/>.</summary>
    public string Fingerprint { get; }

    /// <summary>Gets the pinned target and epoch.</summary>
    public Target Target { get; }

    /// <summary>
    /// Gets the top-level interaction, frozen with the binding. A <see cref="DispatchInteraction.Transaction"/> stays a
    /// transaction whatever its entries, so a proof that settles only a standalone update never settles one.
    /// </summary>
    public DispatchInteraction Interaction { get; }

    /// <summary>Gets all exact identities, including the originally assigned POST IDs.</summary>
    public FrozenSet<QualifiedIdentity> Identities { get; }

    /// <summary>Gets the sentinel frozen for each create target; empty when there is none.</summary>
    public FrozenDictionary<QualifiedIdentity, SentinelId> Sentinels { get; }

    /// <summary>
    /// Gets each sentinel's exact identity, on its target's shard and type; the catalog reserves it with its target
    /// and never commits it.
    /// </summary>
    public IEnumerable<QualifiedIdentity> SentinelIdentities => Sentinels.Select(pair => pair.Value.For(pair.Key));
}

/// <summary>
/// Unit-local authorization for one locked read. Issue only after fencing any previous claimant under the
/// <c>Ledger:{Keyed}</c> applock (never under the lookup L, which names the row, not a lock), checking barriers
/// under identity K and reauthorizing the original binding. Discard this authorization when its
/// unit's work ends, and never persist it. The permit nonce exists only in the original holder's memory and is never
/// persisted or logged. It remains inert until COMMIT is confirmed and the seal is verified. When the send consumes
/// the permit, the nonce transfers to <see cref="ConsumedCapability"/>; the holder keeps it there for Complete and
/// late Applied verification.
/// </summary>
public sealed class ClaimAuthorization
{
    internal ClaimAuthorization(DispatchState claim, PermitBinding authority, string fingerprint)
    {
        Claim = claim ?? throw new ArgumentNullException(nameof(claim));
        Authority = authority ?? throw new ArgumentNullException(nameof(authority));
        Fingerprint = EvidenceGuard.Sha256Hex(fingerprint, nameof(fingerprint));
        Permit = new PermitSecret(authority);
    }

    internal DispatchState Claim { get; }
    internal PermitBinding Authority { get; }
    internal string Fingerprint { get; }
    internal PermitSecret Permit { get; }
}

/// <summary>Holder-only nonce for one issuance. Never serialize, log or send it to a backend.</summary>
internal sealed class PermitSecret
{
    private readonly PermitBinding _authority;
    private byte[]? _nonce;

    internal PermitSecret(PermitBinding authority)
    {
        _authority = authority;
        _nonce = RandomNumberGenerator.GetBytes(PermitCommitment.NonceSize);
        Commitment = PermitCommitment.Create(_nonce, authority);
    }

    internal PermitCommitment Commitment { get; }

    /// <summary>Transfer the secret once, only after verifying irreversible consumption of this sealed permit.</summary>
    /// <remarks>Validates the hash before taking the nonce, so a malformed reference never destroys the witness.</remarks>
    internal ConsumedCapability Consume(string consumptionHash)
    {
        EvidenceGuard.Sha256Hex(consumptionHash, nameof(consumptionHash));
        byte[] nonce = Interlocked.Exchange(ref _nonce, null)
            ?? throw new InvalidOperationException("Permit already consumed.");
        return new ConsumedCapability(_authority, consumptionHash, nonce);
    }
}

/// <summary>
/// Non-transferable witness retained only by the original live execution after irreversible consumption.
/// It cannot send. Neither the consumption record nor the sealed commitment contains the private nonce.
/// Losing it permanently closes the holder-only paths; recovery then needs another certified resolution basis: a fence
/// verified via <see cref="IDispatchFence"/>, or a monotonic proof under a certified write capability.
/// </summary>
public sealed class ConsumedCapability
{
    private readonly byte[] _nonce;

    internal ConsumedCapability(PermitBinding authority, string consumptionHash, byte[] nonce)
    {
        Authority = authority ?? throw new ArgumentNullException(nameof(authority));
        ConsumptionHash = EvidenceGuard.Sha256Hex(consumptionHash, nameof(consumptionHash));
        _nonce = nonce is { Length: PermitCommitment.NonceSize } ? nonce
            : throw new ArgumentException("Expected the holder's 32-byte nonce.", nameof(nonce));
    }

    internal PermitBinding Authority { get; }
    internal string ConsumptionHash { get; }

    internal bool Matches(PermitCommitment commitment) => commitment.Verify(_nonce, Authority);

    /// <summary>
    /// Whether this is the witness of the permit sealed on <paramref name="locked"/>: the same whole authority and,
    /// compared in fixed time, the same commitment.
    /// </summary>
    internal bool Holds(DispatchState locked) =>
        locked.Authority == Authority && locked.PermitCommitment is { } commitment && Matches(commitment);
}

/// <summary>
/// What a unit-verified dispatch record attests. Indeterminate results (5xx, timeout, transport error, torn write or
/// a status the certified profile does not cover) have no fact, so they can never end the operation.
/// </summary>
internal enum DispatchFact
{
    /// <summary>The send has conclusively ended; this says nothing about its effect.</summary>
    Finished = 0,

    /// <summary>Certified attributable success for the exact scope.</summary>
    Applied = 1,

    /// <summary>
    /// A whole-dispatch fact that no copy applied and none still can. It has exactly two sources: the original holder's
    /// <see cref="NotSentProof"/>, or a covering fence plus drained history
    /// (<see cref="WholeDispatchCertification.FromDrainedHistory"/>). A rejection status never establishes it, on any
    /// profile.
    /// </summary>
    DefinitelyNotApplied = 2,

    /// <summary>
    /// The backend attributably reported that the dispatch succeeded without changing anything. Reserved: it needs a
    /// certified backend no-op attribution, which no declared profile has.
    /// </summary>
    SucceededNoChange = 3,
}

/// <summary>Why a whole dispatch is known to have had no effect. A rejection, read-back or idempotency lookup is never a basis.</summary>
internal enum WholeDispatchBasis
{
    /// <summary>The original live holder proved it never handed the dispatch to the transport.</summary>
    HolderNotSent = 1,

    /// <summary>A fence covering the dispatch, plus drained history showing no copy applied.</summary>
    DrainedHistory = 2,
}

/// <summary>
/// Unit-verified certification that one whole dispatch, including every transaction entry and every copy in
/// flight, had no effect. The only way to construct DefinitelyNotApplied evidence. It is built only from a
/// <see cref="NotSentProof"/> or from a <see cref="DispatchFenceProof"/> that covers the dispatch.
/// </summary>
public sealed class WholeDispatchCertification
{
    private WholeDispatchCertification(
        DispatchScope scope, WholeDispatchBasis basis, string contentHash, DispatchFenceProof? fence, NotSentProof? notSent)
    {
        Scope = scope;
        Basis = basis;
        ContentHash = EvidenceGuard.Sha256Hex(contentHash, nameof(contentHash));
        Fence = fence;
        NotSent = notSent;
    }

    internal DispatchScope Scope { get; }
    internal WholeDispatchBasis Basis { get; }
    internal string ContentHash { get; }

    /// <summary>Gets the fence a drained-history certification was built on; <c>Resolve</c> accepts it only with that same fence.</summary>
    internal DispatchFenceProof? Fence { get; }

    /// <summary>
    /// Gets the holder proof a NotSent certification was built from; <c>Complete</c> accepts it only on that proof's
    /// locked read, with its consumed capability and Finished record.
    /// </summary>
    internal NotSentProof? NotSent { get; }

    internal static WholeDispatchCertification ForHolderNotSent(NotSentProof proof) =>
        new(proof.Locked.Scope!, WholeDispatchBasis.HolderNotSent, proof.NotSentRecordHash, fence: null, notSent: proof);

    /// <exception cref="ArgumentException"><paramref name="fence"/> does not cover <paramref name="locked"/>.</exception>
    internal static WholeDispatchCertification FromDrainedHistory(DispatchFenceProof fence, DispatchState locked, string historyHash)
    {
        ArgumentNullException.ThrowIfNull(fence);
        ArgumentNullException.ThrowIfNull(locked);
        if (!fence.Covers(locked))
        {
            throw new ArgumentException("Drained history needs a fence that covers the dispatch.", nameof(fence));
        }

        return new(locked.Scope!, WholeDispatchBasis.DrainedHistory, historyHash, fence, notSent: null);
    }
}

/// <summary>Unit-verified reference to a durable dispatch-finished record or attributable whole-operation outcome.</summary>
public sealed class DispatchEvidence
{
    internal DispatchEvidence(DispatchScope scope, DispatchFact fact, string contentHash)
        : this(scope, fact, contentHash, certification: null)
    {
    }

    internal DispatchEvidence(DispatchScope scope, DispatchFact fact, string contentHash, WholeDispatchCertification? certification)
        : this(scope, fact, contentHash, certification, noOpAttribution: null, noOpEvidenceHash: null)
    {
    }

    /// <exception cref="ArgumentException">
    /// DefinitelyNotApplied lacks a certification for this exact scope, or another fact carries one; SucceededNoChange
    /// lacks a backend-reported attribution with its evidence hash, or another fact carries an attribution or hash; or
    /// the attribution is a gateway elimination, which is never dispatch evidence.
    /// </exception>
    internal DispatchEvidence(
        DispatchScope scope,
        DispatchFact fact,
        string contentHash,
        WholeDispatchCertification? certification,
        NoOpAttribution? noOpAttribution,
        string? noOpEvidenceHash)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Fact = fact;
        ContentHash = EvidenceGuard.Sha256Hex(contentHash, nameof(contentHash));
        if (fact == DispatchFact.DefinitelyNotApplied ? certification?.Scope != scope : certification is not null)
        {
            throw new ArgumentException(
                "DefinitelyNotApplied, and only DefinitelyNotApplied, carries a whole-dispatch certification for its scope.",
                nameof(certification));
        }

        if (fact == DispatchFact.SucceededNoChange)
        {
            if (noOpAttribution != Placement.NoOpAttribution.BackendReported || noOpEvidenceHash is null)
            {
                throw new ArgumentException(
                    "SucceededNoChange needs a backend-reported no-op attribution and its evidence hash.",
                    nameof(noOpAttribution));
            }

            NoOpEvidenceHash = EvidenceGuard.Sha256Hex(noOpEvidenceHash, nameof(noOpEvidenceHash));
        }
        else if (noOpAttribution is not null || noOpEvidenceHash is not null)
        {
            throw new ArgumentException("Only SucceededNoChange carries a no-op attribution.", nameof(noOpAttribution));
        }

        Certification = certification;
        NoOpAttribution = noOpAttribution;
    }

    internal DispatchScope Scope { get; }
    internal DispatchFact Fact { get; }
    internal string ContentHash { get; }

    /// <summary>
    /// Gets the whole-dispatch certification behind DefinitelyNotApplied, otherwise <see langword="null"/>. Kept so the
    /// sealed Completed or Resolved record can bind its basis and content hash.
    /// </summary>
    internal WholeDispatchCertification? Certification { get; }

    /// <summary>Gets the backend-reported attribution for SucceededNoChange, otherwise <see langword="null"/>.</summary>
    internal NoOpAttribution? NoOpAttribution { get; }

    /// <summary>Gets the hash of the backend's no-op report for SucceededNoChange, otherwise <see langword="null"/>.</summary>
    internal string? NoOpEvidenceHash { get; }
}

/// <summary>
/// Unit-owned evidence that the original live holder's dispatch conclusively finished with a certified definite
/// outcome. Never accepted from the caller or recovery, which have no nonce.
/// </summary>
public sealed class CompletionProof
{
    internal CompletionProof(DispatchState locked, ConsumedCapability consumed, DispatchEvidence finished, DispatchEvidence outcome)
    {
        Locked = locked ?? throw new ArgumentNullException(nameof(locked));
        Consumed = consumed ?? throw new ArgumentNullException(nameof(consumed));
        Finished = finished ?? throw new ArgumentNullException(nameof(finished));
        Outcome = outcome ?? throw new ArgumentNullException(nameof(outcome));
        if (locked.Transition != EvidenceTransitions.Dispatched || !consumed.Holds(locked))
        {
            throw new InvalidOperationException("Missing or mismatched live holder proof.");
        }
    }

    internal DispatchState Locked { get; }
    internal ConsumedCapability Consumed { get; }
    internal DispatchEvidence Finished { get; }
    internal DispatchEvidence Outcome { get; }
}

/// <summary>Unit-owned evidence for the original live holder only, never accepted from the caller or recovery.</summary>
public sealed class LateAppliedProof
{
    internal LateAppliedProof(DispatchState locked, ConsumedCapability consumed, DispatchEvidence finished, DispatchEvidence success)
    {
        Locked = locked ?? throw new ArgumentNullException(nameof(locked));
        Consumed = consumed ?? throw new ArgumentNullException(nameof(consumed));
        Finished = finished ?? throw new ArgumentNullException(nameof(finished));
        Success = success ?? throw new ArgumentNullException(nameof(success));
        if (locked.Transition != EvidenceTransitions.Unknown || !consumed.Holds(locked))
        {
            throw new InvalidOperationException("Missing or mismatched live holder proof.");
        }
    }

    internal DispatchState Locked { get; }
    internal ConsumedCapability Consumed { get; }
    internal DispatchEvidence Finished { get; }
    internal DispatchEvidence Success { get; }
}

/// <summary>
/// Pure transition decisions for a locked ledger row. No state or method here contains or returns a capability.
/// </summary>
/// <remarks>
/// Settle pending obligations first. Under shared F and exclusive K including the <c>Ledger:{Keyed}</c> applock
/// and every exact identity, reread latest committed state, conditionally change that same row, commit and seal. Never reuse a stale
/// decision. Only this serialization makes a transition unique; constructing a candidate does not persist it.
/// Persist and restore the entire binding, frozen reference map, reservations, expectations and conflict
/// barriers across transactions and recovery. Invalid transitions are refused, not alternative send paths.
/// The state table in docs/vnext/write-placement.md (Dispatch state machine) is the contract: the live holder goes
/// Claimed → Dispatched → Completed; otherwise Dispatched → Unknown → Resolved. Completed and Resolved are terminal.
/// The census terminal <see cref="EvidenceTransitions.Administered"/> is not a dispatch state: <see cref="Restore"/>
/// refuses it, so a census claim, which is never dispatchable, can never reach <see cref="Authorize"/>.
/// </remarks>
public sealed class DispatchState
{
    /// <summary>Starts at a sealed Claimed admission, never at an unverified evidence record.</summary>
    public DispatchState(AdmissionBinding binding)
        : this(binding ?? throw new ArgumentNullException(nameof(binding)), EvidenceTransitions.Claimed)
    {
    }

    private DispatchState(AdmissionBinding binding, string transition)
    {
        Binding = binding;
        Transition = transition;
    }

    private DispatchState(DispatchState prior, string transition)
    {
        Binding = prior.Binding;
        Transition = transition;
        Authority = prior.Authority;
        SendDeadline = prior.SendDeadline;
        PermitCommitment = prior.PermitCommitment;
    }

    /// <summary>Gets the original immutable admission.</summary>
    public AdmissionBinding Binding { get; }

    /// <summary>Gets the current ledger transition: Claimed, Dispatched, Unknown, Completed or Resolved.</summary>
    public string Transition { get; }

    /// <summary>Gets the original dispatch identifiers after authorization: <see cref="Authority"/>'s scope.</summary>
    public DispatchScope? Scope => Authority?.Scope;

    /// <summary>
    /// Gets the whole authority the permit was issued under after authorization, on the admission's target shard;
    /// <see cref="PermitCommitment"/> covers every field of it.
    /// </summary>
    public PermitBinding? Authority { get; private init; }

    /// <summary>Gets the sealed UTC deadline after authorization, never proof of revocation.</summary>
    public DateTimeOffset? SendDeadline { get; private init; }

    /// <summary>
    /// Gets the sealed Dispatched <c>permitCommitment</c> with its version, retained through Unknown and recovery,
    /// never the nonce. It binds <see cref="Authority"/> and the holder nonce; see <see cref="Placement.PermitCommitment"/>.
    /// </summary>
    public PermitCommitment? PermitCommitment { get; private init; }

    /// <summary>
    /// Gets the certified basis of the Unknown → Resolved transition that produced this state, recorded by the resolve
    /// method itself. Held in memory only: the ledger does not persist it yet.
    /// </summary>
    /// <remarks>
    /// <see langword="null"/> means only that no basis is known on this instance: it was not produced by a resolve, or it
    /// was rebuilt by <see cref="Restore"/>, which cannot know an unpersisted basis. It never means that a resolution
    /// needed no basis; every Resolved state had one.
    /// </remarks>
    internal ResolutionBasis? ResolutionBasis { get; private init; }

    /// <summary>
    /// Rebuilds a persisted ledger state after a restart so a provider can apply <see cref="Blocks"/>,
    /// <see cref="RecordUnknown"/>, the <c>Resolve</c> overloads and the holder paths. Returns state only: it never returns
    /// or creates a capability, nonce, authorization or proof.
    /// </summary>
    /// <remarks>
    /// The inputs must come from the authenticated, sealed ledger record the provider has verified; Restore checks
    /// only their consistency. Claimed carries no deadline, commitment or authority. Dispatched, Unknown, Completed
    /// and Resolved carry all three: a UTC deadline, a commitment (<see cref="Placement.PermitCommitment.Parse"/>
    /// refuses every version but 2) and its authority, for this binding's admission and on its target shard. A
    /// commitment without its authority, or an authority without its commitment, is refused. A restored state grants
    /// nothing. Authorizing a restored Claimed needs a unit-issued <see cref="ClaimAuthorization"/> for that
    /// instance, and the holder paths need the live holder's nonce and authority to match the restored commitment,
    /// so a fabricated commitment is settled only through a non-holder basis: a fence verified via
    /// <see cref="IDispatchFence"/>, or a monotonic proof under a certified write capability. A restored state's
    /// <see cref="ResolutionBasis"/> is <see langword="null"/>: the basis is not yet persisted.
    /// </remarks>
    /// <param name="binding">The sealed admission.</param>
    /// <param name="transition">The persisted ledger transition.</param>
    /// <param name="sendDeadline">The sealed UTC send deadline; <see langword="null"/> for Claimed.</param>
    /// <param name="permitCommitment">The sealed commitment; <see langword="null"/> for Claimed.</param>
    /// <param name="authority">The authority the commitment binds; <see langword="null"/> for Claimed.</param>
    /// <returns>The restored state.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="binding"/> or <paramref name="transition"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The transition is not a dispatch ledger transition, or the other inputs are inconsistent with it.
    /// </exception>
    public static DispatchState Restore(
        AdmissionBinding binding,
        string transition,
        DateTimeOffset? sendDeadline,
        PermitCommitment? permitCommitment,
        PermitBinding? authority)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(transition);
        if (transition == EvidenceTransitions.Claimed)
        {
            return sendDeadline is null && permitCommitment is null && authority is null
                ? new DispatchState(binding)
                : throw new ArgumentException("A Claimed record carries no deadline, commitment or authority.", nameof(transition));
        }

        if (transition is not (EvidenceTransitions.Dispatched or EvidenceTransitions.Unknown
            or EvidenceTransitions.Completed or EvidenceTransitions.Resolved))
        {
            throw new ArgumentException("Not a dispatch ledger transition.", nameof(transition));
        }

        if (sendDeadline is not { } deadline || permitCommitment is null || authority is null)
        {
            throw new ArgumentException(
                "A dispatched record carries its deadline, its commitment and the authority it binds.", nameof(transition));
        }

        if (authority.Scope.AdmissionId != binding.AdmissionId || authority.Shard != binding.Target.ShardAlias)
        {
            throw new ArgumentException("The authority belongs to another admission or shard.", nameof(authority));
        }

        if (deadline.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The sealed deadline is UTC.", nameof(sendDeadline));
        }

        return new DispatchState(binding, transition)
        {
            Authority = authority,
            SendDeadline = deadline,
            PermitCommitment = permitCommitment,
        };
    }

    /// <summary>
    /// Proposes the only Claimed → Dispatched transition. For an abandoned claim exclusively fence the prior
    /// claimant under the <c>Ledger:{Keyed}</c> applock; reauthorize the original grant, profile, epoch, target,
    /// exact reservations, frozen mappings and conditions. Active duplicates return 409. Never reclaim or reissue a dispatched permit.
    /// The sealed commitment is always <see cref="PermitCommitmentVersion.V2"/>, over the authorization's whole
    /// <see cref="PermitBinding"/>, which must be for this admission and on its target shard.
    /// </summary>
    public DispatchState Authorize(ClaimAuthorization authorization, DateTimeOffset sendDeadline)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (Transition != EvidenceTransitions.Claimed || authorization.Claim != this
            || authorization.Authority.Scope.AdmissionId != Binding.AdmissionId
            || authorization.Authority.Shard != Binding.Target.ShardAlias
            || authorization.Fingerprint != Binding.Fingerprint)
        {
            throw new InvalidOperationException("Authorization requires the exclusively held original claim.");
        }

        return new DispatchState(this, EvidenceTransitions.Dispatched)
        {
            Authority = authorization.Authority,
            SendDeadline = sendDeadline.ToUniversalTime(),
            PermitCommitment = authorization.Permit.Commitment,
        };
    }

    /// <summary>
    /// Proposes the only Dispatched → Completed transition, for the original live holder's conclusively finished send
    /// with a definite outcome: certified Applied, SucceededNoChange with a backend-reported attribution, or
    /// DefinitelyNotApplied from the holder's own <see cref="NotSentProof"/> built on this exact locked read, with the
    /// same consumed capability and Finished record as the completion proof. A rejection status is indeterminate on
    /// every profile, and drained-history DefinitelyNotApplied belongs to a fenced <see cref="Resolve(DispatchFenceProof, DispatchEvidence)"/>. The unit
    /// verifies the holder nonce against the sealed commitment on this exact locked read before constructing the proof.
    /// Indeterminate results have no outcome evidence; the operation stays Dispatched until Unknown is due. Recovery
    /// and other actors have no nonce and go through Unknown and a non-holder resolution instead: a fence, or a
    /// monotonic proof under a certified write capability. Completion lifts the barrier; after DefinitelyNotApplied a
    /// reserved identity stays Reserved.
    /// </summary>
    public DispatchState Complete(CompletionProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        bool definite = proof.Outcome switch
        {
            { Fact: DispatchFact.Applied or DispatchFact.SucceededNoChange } => true,
            { Fact: DispatchFact.DefinitelyNotApplied, Certification.NotSent: { } notSent } =>
                ReferenceEquals(notSent.Locked, this)
                && ReferenceEquals(notSent.Consumed, proof.Consumed)
                && ReferenceEquals(notSent.Finished, proof.Finished),
            _ => false,
        };
        if (!definite || Transition != EvidenceTransitions.Dispatched || proof.Locked != this
            || proof.Finished.Scope != Scope || proof.Finished.Fact != DispatchFact.Finished
            || proof.Outcome.Scope != Scope)
        {
            throw new InvalidOperationException("Completion requires the live holder's finished definite outcome.");
        }

        return new DispatchState(this, EvidenceTransitions.Completed);
    }

    /// <summary>
    /// Records indeterminacy strictly after deadline plus skew, without revocation or declaring holder loss.
    /// The send may still execute. Release nothing, never resend, and return 409 to same-key retries.
    /// </summary>
    public DispatchState RecordUnknown(DateTimeOffset now, TimeSpan skew)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(skew, TimeSpan.Zero);
        if (Transition != EvidenceTransitions.Dispatched || SendDeadline is not { } deadline || now - deadline <= skew)
        {
            throw new InvalidOperationException("Dispatch has not passed its deadline and skew margin.");
        }

        return new DispatchState(this, EvidenceTransitions.Unknown);
    }

    /// <summary>
    /// Resolves Unknown → Resolved on the physical basis (<see cref="Placement.ResolutionBasis.Physical"/>): valid
    /// attribution of a definite outcome, Applied or DefinitelyNotApplied certified from drained history on this same
    /// fence, together with a fence verified via <see cref="IDispatchFence"/> (fence plus drain), even for Applied or
    /// attested outcomes. SucceededNoChange and the holder's NotSent are refused here; the holder's NotSent resolves
    /// through <see cref="ResolveNotSent"/>, and a monotonic proof through <see cref="Resolve(MonotonicDispatchProof, BackendLineage, WriteProfileManifest)"/>. Without a certified basis, an
    /// attestation is audit-only and the state remains Unknown. Operator resolution stays disabled until its audit
    /// transition and verification are defined.
    /// </summary>
    /// <remarks>
    /// Call this on a freshly locked read of the <c>Unknown</c> row, in the unit that commits the transition. Unlike a
    /// claim authorization or holder proof, <paramref name="proof"/> is not bound to a read instance: a fence is
    /// irreversible for every dispatch it covers, so it may come from an earlier unit and outlive a reread. One fence
    /// covers every dispatch of its activation authorized on a fenced shard at or below that shard's prior epoch, so
    /// only the outcome is checked against this exact scope. This checks coverage only, so before calling it the same
    /// unit must reverify the proof through <see cref="IDispatchFence.VerifyAsync"/>; a well-formed proof is not
    /// evidence of drain.
    /// </remarks>
    public DispatchState Resolve(DispatchFenceProof? proof, DispatchEvidence outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (Transition != EvidenceTransitions.Unknown || proof is null || !proof.Covers(this)
            || outcome.Scope != Scope
            || !(outcome.Fact == DispatchFact.Applied
                || outcome is { Fact: DispatchFact.DefinitelyNotApplied, Certification: { Basis: WholeDispatchBasis.DrainedHistory } drained }
                    && ReferenceEquals(drained.Fence, proof)))
        {
            throw new InvalidOperationException("Resolution requires matching drain and outcome evidence.");
        }

        return new DispatchState(this, EvidenceTransitions.Resolved) { ResolutionBasis = Placement.ResolutionBasis.Physical };
    }

    /// <summary>
    /// Resolves Unknown → Resolved as Applied on the monotonic basis (<see cref="Placement.ResolutionBasis.Monotonic"/>):
    /// a read that only this dispatch's success could produce, interpreted under a write profile that certifies the
    /// proof's capability. No fence is needed, and the identities change nothing beyond what Applied already means.
    /// Fails closed unless all of these hold: the proof is for this exact scope; <paramref name="profile"/> is the build
    /// the proof was read under and marks the proof's capability <see cref="CapabilityStatus.Certified"/>; the proof's
    /// lineage, the lineage the permit was authorized against, and <paramref name="current"/> are the same; and
    /// everything the proof names belongs to this binding.
    /// </summary>
    /// <remarks>
    /// Call this on a freshly locked read of the <c>Unknown</c> row, in the unit that verified the read and commits the
    /// transition. <paramref name="current"/> is the shard's lineage as that unit reads it: a backend restored, replaced
    /// or advanced to another generation since authorization may have lost or re-applied the write, so its reads
    /// settle nothing for this dispatch. A competing resolution wins.
    /// </remarks>
    /// <param name="proof">The unit-verified monotonic proof.</param>
    /// <param name="current">The target shard's current backend lineage.</param>
    /// <param name="profile">The write profile of the pinned build the shard runs.</param>
    /// <returns>The Resolved state.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">Any of the conditions above fails.</exception>
    public DispatchState Resolve(MonotonicDispatchProof proof, BackendLineage current, WriteProfileManifest profile)
    {
        ArgumentNullException.ThrowIfNull(proof);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(profile);
        if (Transition != EvidenceTransitions.Unknown || Authority is not { } authority
            || proof.Scope != Scope
            || proof.ProfilePin != profile.Pin || !profile.IsCertified(proof.RequiredCapability)
            || proof.Lineage != authority.Lineage || current != authority.Lineage
            || !proof.IsWithin(Binding))
        {
            throw new InvalidOperationException("Monotonic resolution requires a certified proof on the authorized lineage.");
        }

        return new DispatchState(this, EvidenceTransitions.Resolved) { ResolutionBasis = Placement.ResolutionBasis.Monotonic };
    }

    /// <summary>
    /// Allows only the original live holder's certified final Applied outcome as operation-specific fence
    /// and drain. The unit must verify the holder nonce against the sealed commitment on this exact locked
    /// read before constructing the proof. A competing resolution wins; durable records alone never suffice.
    /// </summary>
    public DispatchState ResolveLateApplied(LateAppliedProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (Transition != EvidenceTransitions.Unknown || proof.Locked != this
            || proof.Finished.Scope != Scope || proof.Finished.Fact != DispatchFact.Finished
            || proof.Success.Scope != Scope || proof.Success.Fact != DispatchFact.Applied)
        {
            throw new InvalidOperationException("Late result cannot settle this dispatch.");
        }

        return new DispatchState(this, EvidenceTransitions.Resolved) { ResolutionBasis = Placement.ResolutionBasis.HolderLateApplied };
    }

    /// <summary>
    /// Resolves Unknown → Resolved on the original holder's proof that it never handed the dispatch to the transport,
    /// so no copy exists to apply. The holder check ran when the unit built the proof on this exact locked read; no
    /// fence is needed. A competing resolution wins.
    /// </summary>
    public DispatchState ResolveNotSent(NotSentProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (Transition != EvidenceTransitions.Unknown || proof.Locked != this)
        {
            throw new InvalidOperationException("NotSent cannot settle this dispatch.");
        }

        return new DispatchState(this, EvidenceTransitions.Resolved) { ResolutionBasis = Placement.ResolutionBasis.HolderNotSent };
    }

    /// <summary>One overlapping exact identity blocks the entire competing mutation, regardless of key or interaction.</summary>
    public bool Blocks(IEnumerable<QualifiedIdentity> mutations) =>
        Transition is EvidenceTransitions.Dispatched or EvidenceTransitions.Unknown && Binding.Identities.Overlaps(mutations);
}
