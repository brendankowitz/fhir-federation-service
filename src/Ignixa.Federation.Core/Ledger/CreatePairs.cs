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
    /// Returns whether the pairs match the claims' create entries bijectively, irrespective of order: each create entry (an
    /// identity in a winning binding's frozen sentinel map) has exactly one reserved pair, whose target is that identity,
    /// whose sentinel is <see cref="SentinelId.For"/> of it with the frozen sentinel, and whose rows are both owned by the
    /// owner derived from that binding's ledger key (<see cref="ReservationOwners.OfLedgerEntry"/>); and each pair belongs
    /// to exactly one entry. A missing, ambiguous or differing binding is a mismatch, and the unit must abort.
    /// </summary>
    /// <param name="winningClaims">The bindings of the claims the unit won; an existing admission reuses its frozen reservations and is not one.</param>
    /// <param name="reserved">The create pairs the unit reserved.</param>
    /// <returns><see langword="true"/> when they match; <see langword="false"/> otherwise.</returns>
    public static bool MatchAtFreeze(IReadOnlyCollection<AdmissionBinding> winningClaims, IReadOnlyCollection<ReservedCreate> reserved)
    {
        ArgumentNullException.ThrowIfNull(winningClaims);
        ArgumentNullException.ThrowIfNull(reserved);

        // Each create entry once, with its frozen sentinel and the owner derived from its claim. A target two claims
        // name is ambiguous.
        var entries = new Dictionary<QualifiedIdentity, (SentinelId Sentinel, ReservationOwner Owner)>();
        foreach (AdmissionBinding claim in winningClaims)
        {
            ReservationOwner owner = ReservationOwners.OfLedgerEntry(claim.LedgerKey);
            foreach ((QualifiedIdentity target, SentinelId sentinel) in claim.Sentinels)
            {
                if (!entries.TryAdd(target, (sentinel, owner)))
                {
                    return false;
                }
            }
        }

        var matched = new HashSet<QualifiedIdentity>();
        foreach (ReservedCreate pair in reserved)
        {
            QualifiedIdentity target = pair.Target.Identity;
            if (!entries.TryGetValue(target, out (SentinelId Sentinel, ReservationOwner Owner) entry)
                || !matched.Add(target)
                || pair.Sentinel.Identity != entry.Sentinel.For(target)
                || pair.Target.ReservationOwner != entry.Owner
                || pair.Sentinel.ReservationOwner != entry.Owner)
            {
                return false;
            }
        }

        return matched.Count == entries.Count;
    }
}
