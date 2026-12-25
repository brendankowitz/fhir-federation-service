using System.Collections.Frozen;
using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>Sealed admission binding, shared unchanged by every continuation and outcome.</summary>
public sealed class AdmissionBinding
{
    /// <summary>Freezes the original single-shard identity set before admission, including every transaction entry.</summary>
    public AdmissionBinding(string ledgerKey, Guid admissionId, string fingerprint, Target target, IReadOnlyList<QualifiedIdentity> identities)
    {
        ArgumentNullException.ThrowIfNull(target);
        LedgerKey = EvidenceGuard.EvenLowerHex(ledgerKey, nameof(ledgerKey));
        AdmissionId = EvidenceGuard.Nonempty(admissionId, nameof(admissionId));
        Fingerprint = EvidenceGuard.EvenLowerHex(fingerprint, nameof(fingerprint));
        Target = target;
        Identities = identities.ToFrozenSet();
        if (Identities.Count == 0 || Identities.Any(id => id is null || id.ShardAlias != target.ShardAlias))
        {
            throw new ArgumentException("Expected exact identities on one target shard.", nameof(identities));
        }
    }

    /// <summary>Gets the scoped ledger digest L, never the raw caller key.</summary>
    public string LedgerKey { get; }

    /// <summary>Gets the original sealed admission ID.</summary>
    public Guid AdmissionId { get; }

    /// <summary>Gets the keyed fingerprint before substitutions.</summary>
    public string Fingerprint { get; }

    /// <summary>Gets the pinned target and epoch.</summary>
    public Target Target { get; }

    /// <summary>Gets all exact identities, including the originally assigned POST IDs.</summary>
    public FrozenSet<QualifiedIdentity> Identities { get; }
}

/// <summary>Verified observations for the sole operation-specific exception, never inferred from stored IDs.</summary>
public sealed record LateAppliedProof(
    DispatchScope Scope,
    bool OriginalLiveHolder,
    bool IrrevocablyConsumed,
    bool DispatchFinished,
    bool CertifiedAttributableFinalSuccess)
{
    /// <summary>Gets the original dispatch to which the proof is attributed.</summary>
    public DispatchScope Scope { get; } = Scope ?? throw new ArgumentNullException(nameof(Scope));

    /// <summary>Gets whether the live holder itself is settling its original operation.</summary>
    public bool OriginalLiveHolder { get; } = OriginalLiveHolder;

    /// <summary>Gets whether the capability is irrevocably consumed.</summary>
    public bool IrrevocablyConsumed { get; } = IrrevocablyConsumed;

    /// <summary>Gets whether the exact dispatch is conclusively finished.</summary>
    public bool DispatchFinished { get; } = DispatchFinished;

    /// <summary>Gets whether certified evidence proves final success for the entire operation.</summary>
    public bool CertifiedAttributableFinalSuccess { get; } = CertifiedAttributableFinalSuccess;
}

/// <summary>
/// Pure transition decisions for a locked ledger row. No state or method here contains or returns a capability.
/// </summary>
/// <remarks>
/// Settle pending obligations first. Under shared F and exclusive K including L and every exact identity,
/// reread latest committed state, conditionally change that same row, commit and seal. Never reuse a stale
/// decision. Only this serialization makes a transition unique; constructing a candidate does not persist it.
/// Persist and restore the entire binding, frozen reference map, reservations, expectations and conflict
/// barriers across transactions and recovery. Invalid transitions are refused, not alternative send paths.
/// </remarks>
public sealed class DispatchState
{
    /// <summary>Starts at a sealed Claimed admission, never at an unverified evidence record.</summary>
    public DispatchState(AdmissionBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        Binding = binding;
        Transition = EvidenceTransitions.Claimed;
    }

    private DispatchState(DispatchState prior, string transition)
    {
        Binding = prior.Binding;
        Transition = transition;
        Scope = prior.Scope;
        SendDeadline = prior.SendDeadline;
    }

    /// <summary>Gets the original immutable admission.</summary>
    public AdmissionBinding Binding { get; }

    /// <summary>Gets the current ledger transition on the authorization/Unknown path.</summary>
    public string Transition { get; }

    /// <summary>Gets the original dispatch identifiers after authorization.</summary>
    public DispatchScope? Scope { get; private init; }

    /// <summary>Gets the sealed UTC deadline after authorization, never proof of revocation.</summary>
    public DateTimeOffset? SendDeadline { get; private init; }

    /// <summary>
    /// Proposes the only Claimed → Dispatched transition. For an abandoned claim exclusively fence the prior
    /// claimant under L; reauthorize the original grant, profile, epoch, target, exact reservations, frozen
    /// mappings and conditions. Active duplicates return 409. Never reclaim or reissue a dispatched permit.
    /// </summary>
    public DispatchState Authorize(DispatchScope scope, DateTimeOffset sendDeadline, string fingerprint,
        bool exclusiveClaim, bool reauthorized)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (Transition != EvidenceTransitions.Claimed || !exclusiveClaim || !reauthorized
            || scope.AdmissionId != Binding.AdmissionId || fingerprint != Binding.Fingerprint)
        {
            throw new InvalidOperationException("Authorization requires the exclusively held original claim.");
        }

        return new DispatchState(this, EvidenceTransitions.Dispatched)
        {
            Scope = scope,
            SendDeadline = sendDeadline.ToUniversalTime(),
        };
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
    /// Requires both valid attribution and fence plus drain even for Applied or attested outcomes. Without
    /// the fence, an attestation is audit-only and the state remains Unknown. Operator resolution stays
    /// disabled until its audit transition and verification are defined.
    /// </summary>
    public DispatchState Resolve(DispatchFenceProof? proof, bool attributableOutcome)
    {
        if (Transition != EvidenceTransitions.Unknown || proof is null || proof.Scope != Scope || !attributableOutcome)
        {
            throw new InvalidOperationException("Resolution requires matching drain and outcome evidence.");
        }

        return new DispatchState(this, EvidenceTransitions.Resolved);
    }

    /// <summary>
    /// Allows only the original live holder's certified final Applied outcome as operation-specific fence
    /// and drain. A competing resolution wins; other late results are evidence for the operator path only.
    /// </summary>
    public DispatchState ResolveLateApplied(LateAppliedProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (Transition != EvidenceTransitions.Unknown || proof.Scope != Scope || !proof.OriginalLiveHolder
            || !proof.IrrevocablyConsumed || !proof.DispatchFinished || !proof.CertifiedAttributableFinalSuccess)
        {
            throw new InvalidOperationException("Late result cannot settle this dispatch.");
        }

        return new DispatchState(this, EvidenceTransitions.Resolved);
    }

    /// <summary>One overlapping exact identity blocks the entire competing mutation, regardless of key or interaction.</summary>
    public bool Blocks(IEnumerable<QualifiedIdentity> mutations) =>
        Transition is EvidenceTransitions.Dispatched or EvidenceTransitions.Unknown && Binding.Identities.Overlaps(mutations);
}
