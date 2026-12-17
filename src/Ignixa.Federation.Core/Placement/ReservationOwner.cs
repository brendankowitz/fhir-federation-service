using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The opaque token naming the admission attempt that reserved an identity. Exactly 32 random bytes, written as 64
/// lowercase hex characters.
/// </summary>
/// <remarks>
/// The owner lets a retry recognise its own reservation; it is a capability, so <see cref="ToString"/> never reveals it.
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
