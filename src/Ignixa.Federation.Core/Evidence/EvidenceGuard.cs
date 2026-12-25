using System.Text.RegularExpressions;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>Construction checks shared by the evidence values.</summary>
internal static partial class EvidenceGuard
{
    internal static Guid Nonempty(Guid value, string name) =>
        value != Guid.Empty ? value : throw new ArgumentException("Must not be empty.", name);

    /// <summary>Requires a nonempty, even-length string of lowercase hex characters.</summary>
    public static string EvenLowerHex(string value, string name)
    {
        ArgumentNullException.ThrowIfNull(value, name);
        return EvenHexPattern().IsMatch(value)
            ? value
            : throw new ArgumentException("Must be nonempty, even-length lowercase hex.", name);
    }

    /// <summary>Requires exactly 64 lowercase hex characters (a SHA-256 digest).</summary>
    public static string Sha256Hex(string value, string name)
    {
        ArgumentNullException.ThrowIfNull(value, name);
        return Sha256Pattern().IsMatch(value)
            ? value
            : throw new ArgumentException("Must be 64 lowercase hex characters.", name);
    }

    [GeneratedRegex(@"\A(?:[0-9a-f]{2})+\z", RegexOptions.CultureInvariant)]
    private static partial Regex EvenHexPattern();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();
}
