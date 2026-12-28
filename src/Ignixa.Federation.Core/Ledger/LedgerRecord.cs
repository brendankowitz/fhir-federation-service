using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// A ledger row read back and verified: its restored <see cref="DispatchState"/>, its opened replay facts and claim facts,
/// its operation identity keys and its row version. Built only by <see cref="Restore"/>, which rejects any disagreement
/// between the stored row and what the facts recompute.
/// </summary>
/// <remarks>Immutable and thread-safe. A restored state grants nothing (see <see cref="DispatchState.Restore"/>).</remarks>
public sealed class LedgerRecord
{
    private LedgerRecord(DispatchState state, LedgerReplayFacts facts, ClaimFacts claimFacts, string[] identityKeys, ulong version)
    {
        State = state;
        Facts = facts;
        ClaimFacts = claimFacts;

        // A read-only view over a private copy, as for LedgerIntent.
        IdentityKeys = Array.AsReadOnly<string>([.. identityKeys]);
        Version = version;
    }

    /// <summary>Gets the restored state.</summary>
    public DispatchState State { get; }

    /// <summary>Gets the original admission binding, rebuilt from the row and its verified facts.</summary>
    public AdmissionBinding Binding => State.Binding;

    /// <summary>Gets the opened replay facts.</summary>
    public LedgerReplayFacts Facts { get; }

    /// <summary>Gets the claim facts opened from the claim's ClaimFacts evidence record (#118).</summary>
    public ClaimFacts ClaimFacts { get; }

    /// <summary>Gets the stored operation identity keys, in ordinal order.</summary>
    public IReadOnlyList<string> IdentityKeys { get; }

    /// <summary>Gets the row version, which changes with every update of the row.</summary>
    public ulong Version { get; }

    /// <summary>
    /// Restores a stored row from its plain columns and its opened replay facts. The facts must rebuild the stored ledger
    /// key L from the configured federation, name the stored admission, and recompute exactly the stored operation
    /// identity keys. The claim facts must belong to the same admission: its ID, interaction kind, identities and target;
    /// a create's frozen sentinel map is restored from the claim facts' CreatePair placement.
    /// Format v1 restores <c>Claimed</c> only; later transitions carry facts it does not hold.
    /// </summary>
    /// <param name="federation">The configured federation identity, never taken from the facts.</param>
    /// <param name="ledgerKey">The stored ledger key L.</param>
    /// <param name="transition">The stored state.</param>
    /// <param name="target">The stored pinned target.</param>
    /// <param name="admissionId">The stored admission ID.</param>
    /// <param name="facts">The facts opened from the stored envelope for <paramref name="ledgerKey"/>.</param>
    /// <param name="claimFacts">The claim facts opened from the claim's ClaimFacts evidence record.</param>
    /// <param name="identityKeys">The stored operation identity keys.</param>
    /// <param name="version">The stored row version.</param>
    /// <param name="keys">The federation identity key protector.</param>
    /// <returns>The record.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Any stored value disagrees with what the facts recompute, the state is not <c>Claimed</c>, the stored interaction
    /// kind is not <c>update</c>, <c>delete</c> or <c>create</c> (ordinal), or the identities do not have that
    /// interaction's shape.
    /// </exception>
    public static LedgerRecord Restore(
        string federation,
        string ledgerKey,
        string transition,
        Target target,
        Guid admissionId,
        LedgerReplayFacts facts,
        ClaimFacts claimFacts,
        IReadOnlyCollection<string> identityKeys,
        ulong version,
        IPlacementKeyProtector keys)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(claimFacts);
        ArgumentNullException.ThrowIfNull(identityKeys);
        ArgumentNullException.ThrowIfNull(keys);
        if (transition != EvidenceTransitions.Claimed)
        {
            throw new ArgumentException("Replay facts format v1 restores a Claimed record only.", nameof(transition));
        }

        LedgerIntent.RequireAgreement(federation, ledgerKey, admissionId, facts, keys);
        string[] expected = LedgerIntent.IdentityKeysOf(facts, keys);
        string[] stored = [.. identityKeys.Order(StringComparer.Ordinal)];
        if (!expected.AsSpan().SequenceEqual(stored))
        {
            throw new ArgumentException("The stored operation identities differ from the replay facts.", nameof(identityKeys));
        }

        if (!claimFacts.BelongsTo(admissionId, facts.InteractionKind, facts.Identities, target, claimFacts.Sentinels))
        {
            throw new ArgumentException("The claim facts belong to another admission.", nameof(claimFacts));
        }

        // The same mapping LedgerIntent.Create required of the claim; a stored kind outside it is inconsistent data. A
        // create's frozen sentinel map is restored from its sealed CreatePair placement, so the binding is the one it
        // claimed with.
        var binding = new AdmissionBinding(
            ledgerKey, admissionId, facts.Fingerprint, target, LedgerIntent.InteractionOf(facts), [.. facts.Identities], claimFacts.Sentinels);
        return new LedgerRecord(
            DispatchState.Restore(binding, transition, sendDeadline: null, permitCommitment: null, authority: null), facts, claimFacts, stored, version);
    }
}
