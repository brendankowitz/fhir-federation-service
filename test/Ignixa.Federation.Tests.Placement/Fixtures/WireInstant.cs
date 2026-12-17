using System.Globalization;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Tests.Placement.Fixtures;

/// <summary>
/// Reads a FHIR instant exactly: seconds, an optional fraction of at least one digit, and a zone that is <c>Z</c> or
/// <c>±hh:mm</c>. A zoneless value is refused rather than read in the machine's zone, so the result is the same on
/// every machine.
/// </summary>
internal static partial class WireInstant
{
    private const int TickDigits = 7;

    /// <summary>
    /// Parses <paramref name="text"/>. Trailing zeros in the fraction are insignificant, however many there are; a
    /// fraction that is still finer than a tick is refused, because no stored instant equals it without rounding.
    /// </summary>
    public static bool TryParse(string? text, out DateTimeOffset instant)
    {
        instant = default;
        if (text is null || Shape().Match(text) is not { Success: true } match)
        {
            return false;
        }

        string fraction = match.Groups["fraction"].Value.TrimEnd('0');
        string zone = match.Groups["zone"].Value;
        if (fraction.Length > TickDigits
            || !DateTimeOffset.TryParseExact(
                match.Groups["seconds"].Value + (zone == "Z" ? "+00:00" : zone),
                "yyyy-MM-dd'T'HH:mm:sszzz",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateTimeOffset seconds))
        {
            return false;
        }

        instant = fraction.Length == 0
            ? seconds
            : seconds.AddTicks(int.Parse(fraction.PadRight(TickDigits, '0'), NumberStyles.None, CultureInfo.InvariantCulture));
        return true;
    }

    // [0-9], not \d, which also matches non-ASCII digits; \z, not $, which also matches before a final newline.
    [GeneratedRegex(@"^(?<seconds>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\.(?<fraction>[0-9]+))?(?<zone>Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
