using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The deterministic owner of a reserved identity, derived from the admission ledger entry that reserved it. Exactly
/// 32 bytes, written as 64 lowercase hex characters.
/// </summary>
/// <remarks>
/// <para>
/// The owner is the SHA-256 of the framed ledger kind and the ledger lookup L (from
/// <see cref="IPlacementKeyProtector.ProtectLedgerLookup"/>), never a raw caller key and never random, so a replay of
/// the same ledger entry derives the same owner and recognises its own reservation. A batch
/// child derives its owner from its stable keyed child key; a census chunk's identities are owned by
/// <c>ReservationOwners.OfLedgerEntry(L)</c> of the chunk's ledger entry (Addendum 12, #169).
/// This type only carries and parses the owner; the derivation belongs to the ledger.
/// </para>
/// <para>
/// The owner is derived from caller-supplied keys, so <see cref="ToString"/> never reveals it.
/// </para>
/// </remarks>
public sealed partial record ReservationOwner
{
    private ReservationOwner(string value) => Value = value;

    /// <summary>Gets the owner as 64 lowercase hex characters.</summary>
    public string Value { get; }

    /// <summary>Parses a reservation owner.</summary>
    /// <param name="value">Exactly 64 lowercase hex characters.</param>
    /// <returns>The owner.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is not 64 lowercase hex characters.</exception>
    public static ReservationOwner Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Pattern().IsMatch(value)
            ? new ReservationOwner(value)
            : throw new ArgumentException("Invalid reservation owner: must be 64 lowercase hex characters.", nameof(value));
    }

    /// <summary>Returns a redacted description that does not reveal the owner.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => "ReservationOwner { Value = <redacted> }";

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
