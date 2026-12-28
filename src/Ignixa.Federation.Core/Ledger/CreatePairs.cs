using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The freeze-time match of a unit's newly reserved create pairs to the create entries of its winning claims (Addendum 9
/// R3), before any evidence is appended.
/// </summary>
public static class CreatePairs
{
    /// <summary>
    /// Returns whether the pairs match the claims' creates bijectively, irrespective of order: each pair a winning claim
    /// must have reserved (<see cref="CreateEvidence.PairsOf"/>: one per <c>CreatePair</c> placement of its claim facts)
    /// has exactly one reserved pair equal to it in full, so with the same target identity and shard alias, sentinel,
    /// placement key, placement epoch and reservation owner on both rows; and each reserved pair is one of them. A
    /// missing, ambiguous or differing pair, or a target two claims name, is a mismatch, and the unit must abort.
    /// </summary>
    /// <remarks>
    /// The epoch compared is the one the claim pinned in its target. A reservation under another epoch, because the key
    /// was reassigned between admission and the reservation, is a mismatch: the unit is refused as a 503 rather than
    /// committing a create its claim did not place.
    /// </remarks>
    /// <param name="winningClaims">The claims the unit won; an existing admission reuses its frozen reservations and is not one.</param>
    /// <param name="reserved">The create pairs the unit reserved.</param>
    /// <returns><see langword="true"/> when they match; <see langword="false"/> otherwise.</returns>
    public static bool MatchAtFreeze(IReadOnlyCollection<LedgerIntent> winningClaims, IReadOnlyCollection<ReservedCreate> reserved)
    {
        ArgumentNullException.ThrowIfNull(winningClaims);
        ArgumentNullException.ThrowIfNull(reserved);

        // Each expected pair once, by its target. A target two claims name is ambiguous.
        var expected = new Dictionary<QualifiedIdentity, ReservedCreate>();
        foreach (ReservedCreate pair in winningClaims.SelectMany(CreateEvidence.PairsOf))
        {
            if (!expected.TryAdd(pair.Target.Identity, pair))
            {
                return false;
            }
        }

        var matched = new HashSet<QualifiedIdentity>();
        foreach (ReservedCreate pair in reserved)
        {
            if (!expected.TryGetValue(pair.Target.Identity, out ReservedCreate? owed) || !matched.Add(pair.Target.Identity) || pair != owed)
            {
                return false;
            }
        }

        return matched.Count == expected.Count;
    }
}
