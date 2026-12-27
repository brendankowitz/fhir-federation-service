using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// A <c>Claimed</c> admission ready to persist: the sealed admission binding, its replay facts, and the keyed
/// operation identity keys that index the cross-key barrier. Built only by <see cref="Create"/>, which checks that the
/// facts belong to the binding and rebuild its ledger key.
/// </summary>
/// <remarks>Immutable and thread-safe. It holds the replay facts in plaintext; a store seals them before writing.</remarks>
public sealed class LedgerIntent
{
    private LedgerIntent(AdmissionBinding binding, LedgerReplayFacts facts, ClaimFacts claimFacts, string[] identityKeys)
    {
        Binding = binding;
        Facts = facts;
        ClaimFacts = claimFacts;

        // A read-only view over a private copy: no cast or write through the exposed list can change a validated key.
        IdentityKeys = Array.AsReadOnly<string>([.. identityKeys]);
    }

    /// <summary>Gets the sealed admission binding: L, admission ID, fingerprint, target and exact identities.</summary>
    public AdmissionBinding Binding { get; }

    /// <summary>Gets the replay facts, which a store persists only sealed. They carry no claim-facts hash yet.</summary>
    public LedgerReplayFacts Facts { get; }

    /// <summary>Gets the claim facts (#118), which a store seals once into the claim's ClaimFacts evidence record.</summary>
    public ClaimFacts ClaimFacts { get; }

    /// <summary>
    /// Gets one operation identity key per exact identity, in ordinal order: 64 lowercase hex characters each, from
    /// <see cref="OperationIdentityKey"/>. The persisted barrier holds these, never an identity's text.
    /// </summary>
    public IReadOnlyList<string> IdentityKeys { get; }

    /// <summary>
    /// Builds the intent, checking that the facts belong to the binding and rebuild its ledger key, and that the facts'
    /// interaction kind is the binding's frozen interaction, so a record read back restores the binding it was claimed with.
    /// </summary>
    /// <param name="federation">The configured federation identity, never taken from the facts.</param>
    /// <param name="binding">The sealed admission binding.</param>
    /// <param name="facts">The replay facts, with no claim-facts hash: the store adds it after sealing the claim facts.</param>
    /// <param name="claimFacts">The claim facts.</param>
    /// <param name="keys">The federation identity key protector.</param>
    /// <returns>The intent.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The facts name another admission, fingerprint or identity set, rebuild another ledger key than the binding's, or
    /// carry an interaction kind that is not <c>update</c> or <c>delete</c> (ordinal), or already carry a claim-facts hash;
    /// or the binding's interaction is not the one the facts' kind names; or the claim facts name another admission or
    /// interaction kind, other identities than the binding's, or another target.
    /// </exception>
    public static LedgerIntent Create(string federation, AdmissionBinding binding, LedgerReplayFacts facts, ClaimFacts claimFacts, IPlacementKeyProtector keys)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(claimFacts);
        ArgumentNullException.ThrowIfNull(keys);
        RequireAgreement(federation, binding.LedgerKey, binding.AdmissionId, facts, keys);
        if (facts.Fingerprint != binding.Fingerprint || !facts.Identities.SetEquals(binding.Identities))
        {
            throw new ArgumentException("The replay facts belong to another admission.", nameof(facts));
        }

        if (InteractionOf(facts) != binding.Interaction)
        {
            throw new ArgumentException("The binding's interaction is not the claimed interaction kind.", nameof(binding));
        }

        if (facts.ClaimFactsHash is not null)
        {
            throw new ArgumentException("The replay facts of an admission carry no claim-facts hash; the store sets it.", nameof(facts));
        }

        if (claimFacts.AdmissionId != binding.AdmissionId
            || !string.Equals(claimFacts.InteractionKind, facts.InteractionKind, StringComparison.Ordinal)
            || !claimFacts.EntryIdentities.ToHashSet().SetEquals(binding.Identities)
            || claimFacts.EntryIdentities.Count() != binding.Identities.Count
            || claimFacts.Targets.Any(target => target.Target != binding.Target))
        {
            throw new ArgumentException("The claim facts belong to another admission.", nameof(claimFacts));
        }

        return new LedgerIntent(binding, facts, claimFacts, IdentityKeysOf(facts, keys));
    }

    /// <summary>
    /// Requires this intent to have been built with <paramref name="federation"/> and <paramref name="keys"/>: its facts
    /// must rebuild its ledger key L and name its admission, and its operation identity keys must be exactly the ones
    /// <paramref name="keys"/> derives. A store calls it with its own configuration before writing anything, so it never
    /// persists a record it could not verify on read.
    /// </summary>
    /// <param name="federation">The store's configured federation identity.</param>
    /// <param name="keys">The store's federation identity key protector.</param>
    /// <exception cref="ArgumentNullException"><paramref name="keys"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The intent was built with another federation or identity key.</exception>
    public void RequireBuiltWith(string federation, IPlacementKeyProtector keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        RequireAgreement(federation, Binding.LedgerKey, Binding.AdmissionId, Facts, keys);
        if (!IdentityKeysOf(Facts, keys).AsSpan().SequenceEqual([.. IdentityKeys]))
        {
            throw new ArgumentException("The operation identity keys were built with another identity key.", nameof(keys));
        }
    }

    /// <summary>
    /// Computes the operation identity key of one exact identity: the <see cref="PlacementLockKey.Keyed"/> value of its
    /// identity lock, <see cref="IPlacementKeyProtector.ProtectLock"/> with <see cref="PlacementLockClass.Identity"/> over
    /// <see cref="PlacementFrame.Exact"/>, the one persisted index key for an exact identity. It names the identity across
    /// attempts, activations and ledger keys, and is the same value the identity's K lock and identity record use.
    /// </summary>
    /// <param name="identity">The exact identity.</param>
    /// <param name="keys">The federation identity key protector.</param>
    /// <returns>64 lowercase hex characters.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static string OperationIdentityKey(QualifiedIdentity identity, IPlacementKeyProtector keys)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(keys);
        return keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity)).Keyed;
    }

    /// <summary>Requires the facts to name this admission and to rebuild this ledger key from the configured federation.</summary>
    internal static void RequireAgreement(string federation, string ledgerKey, Guid admissionId, LedgerReplayFacts facts, IPlacementKeyProtector keys)
    {
        string rebuilt = keys.ProtectLedgerLookup(PlacementFrame.Ledger(federation, facts.StableCaller, facts.InteractionKind, facts.IdempotencyToken));
        if (!string.Equals(rebuilt, ledgerKey, StringComparison.Ordinal))
        {
            throw new ArgumentException("The replay facts do not rebuild the ledger key.", nameof(facts));
        }

        if (facts.AdmissionId != admissionId)
        {
            throw new ArgumentException("The replay facts belong to another admission.", nameof(facts));
        }
    }

    // The facts' interaction kind, matched ordinally, is the binding's top-level interaction: Create requires it of a claim
    // and Restore rebuilds the binding from it, through this one mapping so the two never drift. A claim admits only kinds
    // that cannot create (V1 rejects upserts); any other kind is refused, never guessed. The catalog slice widens this
    // vocabulary when it makes creates claimable, never before.
    internal static DispatchInteraction InteractionOf(LedgerReplayFacts facts) => facts.InteractionKind switch
    {
        "update" => DispatchInteraction.Update,
        "delete" => DispatchInteraction.Delete,
        _ => throw new ArgumentException("The interaction kind is not one a claim admits.", nameof(facts)),
    };

    /// <summary>The operation identity keys of the facts' identities, in ordinal order.</summary>
    internal static string[] IdentityKeysOf(LedgerReplayFacts facts, IPlacementKeyProtector keys) =>
        [.. facts.Identities.Select(identity => OperationIdentityKey(identity, keys)).Order(StringComparer.Ordinal)];
}
