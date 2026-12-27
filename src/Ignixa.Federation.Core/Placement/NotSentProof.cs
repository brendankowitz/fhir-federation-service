using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Unit-owned evidence that the original live holder consumed its one-use capability but never handed the dispatch to
/// the transport, so no copy exists that could apply. It is the only source of holder-NotSent DefinitelyNotApplied:
/// the proof builds its own <see cref="WholeDispatchCertification"/> and outcome. Never accepted from the caller or
/// recovery, which have no nonce. NotSent is independent of the backend, so it carries no lineage.
/// </summary>
public sealed class NotSentProof
{
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reason"/> is undefined.</exception>
    /// <exception cref="ArgumentException"><paramref name="notSentRecordHash"/> is not a SHA-256 hex digest.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="locked"/> is not Dispatched or Unknown, <paramref name="consumed"/> is not its live holder, or
    /// <paramref name="finished"/> is not the Finished record for its scope.
    /// </exception>
    internal NotSentProof(
        DispatchState locked,
        ConsumedCapability consumed,
        DispatchEvidence finished,
        string notSentRecordHash,
        NotSentReason reason)
    {
        Locked = locked ?? throw new ArgumentNullException(nameof(locked));
        Consumed = consumed ?? throw new ArgumentNullException(nameof(consumed));
        Finished = finished ?? throw new ArgumentNullException(nameof(finished));
        NotSentRecordHash = EvidenceGuard.Sha256Hex(notSentRecordHash, nameof(notSentRecordHash));
        Reason = Enum.IsDefined(reason) ? reason : throw new ArgumentOutOfRangeException(nameof(reason));
        if (locked.Transition is not (EvidenceTransitions.Dispatched or EvidenceTransitions.Unknown)
            || !consumed.Holds(locked)
            || finished.Scope != locked.Scope || finished.Fact != DispatchFact.Finished)
        {
            throw new InvalidOperationException("Missing or mismatched live holder proof.");
        }

        Certification = WholeDispatchCertification.ForHolderNotSent(this);
        Outcome = new DispatchEvidence(locked.Scope!, DispatchFact.DefinitelyNotApplied, notSentRecordHash, Certification);
    }

    internal DispatchState Locked { get; }
    internal ConsumedCapability Consumed { get; }
    internal DispatchEvidence Finished { get; }
    internal string NotSentRecordHash { get; }
    internal NotSentReason Reason { get; }
    internal WholeDispatchCertification Certification { get; }

    /// <summary>Gets the holder-NotSent DefinitelyNotApplied outcome, for <see cref="DispatchState.Complete"/> from Dispatched.</summary>
    internal DispatchEvidence Outcome { get; }
}
