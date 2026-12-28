using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The ledger's derivation of a reservation owner (<see cref="ReservationOwner"/>): the SHA-256 of the framed ledger kind
/// and the ledger key L. A replay of the same ledger entry derives the same owner, and two entries never share one.
/// </summary>
/// <remarks>
/// Batch children (their stable keyed child keys) have their own derivation, which arrives with them. Census chunks
/// need none: a census chunk's identities are owned by <see cref="OfLedgerEntry"/> of the chunk's ledger entry
/// (Addendum 12, #169).
/// Exposed so the freeze-time pair match (<see cref="CreatePairs"/>) and the catalog derive the owner the same way.
/// </remarks>
public static class ReservationOwners
{
    // The ledger frame's kind, as PlacementFrame.Ledger frames it; it domain-separates ledger owners from other framed hashes.
    private static readonly byte[] LedgerKind = [(byte)PlacementFrameKind.Ledger];

    /// <summary>Derives the owner of the identities a ledger entry reserves.</summary>
    /// <param name="ledgerKey">The entry's ledger key L, 64 lowercase hex characters.</param>
    /// <returns>The owner.</returns>
    /// <exception cref="ArgumentException"><paramref name="ledgerKey"/> is not 64 lowercase hex characters.</exception>
    public static ReservationOwner OfLedgerEntry(string ledgerKey)
    {
        byte[] l = Convert.FromHexString(EvidenceGuard.Sha256Hex(ledgerKey, nameof(ledgerKey)));
        return ReservationOwner.Parse(Convert.ToHexStringLower(SHA256.HashData(PlacementFraming.Frame(LedgerKind, l))));
    }
}
