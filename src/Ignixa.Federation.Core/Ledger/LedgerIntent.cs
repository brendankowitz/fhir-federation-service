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
    private LedgerIntent(AdmissionBinding binding, LedgerReplayFacts facts, IReadOnlyList<string> identityKeys)
    {
        Binding = binding;
        Facts = facts;
        IdentityKeys = identityKeys;
    }

    /// <summary>Gets the sealed admission binding: L, admission ID, fingerprint, target and exact identities.</summary>
    public AdmissionBinding Binding { get; }

    /// <summary>Gets the replay facts, which a store persists only sealed.</summary>
    public LedgerReplayFacts Facts { get; }

    /// <summary>
    /// Gets one operation identity key per exact identity, in ordinal order: 64 lowercase hex characters each, from
    /// <see cref="OperationIdentityKey"/>. The persisted barrier holds these, never an identity's text.
    /// </summary>
    public IReadOnlyList<string> IdentityKeys { get; }

    /// <summary>Builds the intent, checking that the facts belong to the binding and rebuild its ledger key.</summary>
    /// <param name="federation">The configured federation identity, never taken from the facts.</param>
    /// <param name="binding">The sealed admission binding.</param>
    /// <param name="facts">The replay facts.</param>
    /// <param name="keys">The federation identity key protector.</param>
    /// <returns>The intent.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The facts name another admission, fingerprint or identity set, or rebuild another ledger key than the binding's.
    /// </exception>
    public static LedgerIntent Create(string federation, AdmissionBinding binding, LedgerReplayFacts facts, IPlacementKeyProtector keys)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(keys);
        RequireAgreement(federation, binding.LedgerKey, binding.AdmissionId, facts, keys);
        if (facts.Fingerprint != binding.Fingerprint || !facts.Identities.SetEquals(binding.Identities))
        {
            throw new ArgumentException("The replay facts belong to another admission.", nameof(facts));
        }

        return new LedgerIntent(binding, facts, IdentityKeysOf(facts, keys));
    }

    /// <summary>
    /// Computes the operation identity key of one exact identity: the record key of its identity evidence chain,
    /// <see cref="IPlacementKeyProtector.ProtectRecordKey"/> over <see cref="PlacementFrame.Chain"/> of
    /// <see cref="PlacementFrame.Exact"/>. It names the identity across attempts, activations and ledger keys.
    /// </summary>
    /// <param name="identity">The exact identity.</param>
    /// <param name="keys">The federation identity key protector.</param>
    /// <returns>64 lowercase hex characters.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static string OperationIdentityKey(QualifiedIdentity identity, IPlacementKeyProtector keys)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(keys);
        return keys.ProtectRecordKey(PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(identity)));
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

    /// <summary>The operation identity keys of the facts' identities, in ordinal order.</summary>
    internal static string[] IdentityKeysOf(LedgerReplayFacts facts, IPlacementKeyProtector keys) =>
        [.. facts.Identities.Select(identity => OperationIdentityKey(identity, keys)).Order(StringComparer.Ordinal)];
}
