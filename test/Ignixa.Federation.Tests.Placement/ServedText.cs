using System.Text.Json;
using System.Text.RegularExpressions;
using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// The text a server chose for a walk. That covers every string value in the page bodies, both as written and
/// JSON-decoded, and every continuation token, both as served and as decoded. A finding detail names structure, never served text, so a detail can be
/// logged without leaking a resource or a cursor.
/// </summary>
internal static partial class ServedText
{
    /// <summary>The body values a detail names by design: the structure it checks, never a value the server chose.</summary>
    private static readonly string[] Structural = ["Bundle", "searchset", "self", "next", "match", "include", "Patient", "Observation"];

    /// <summary>
    /// Asserts that no detail in <paramref name="findings"/> contains a continuation token or a served value from any
    /// page of <paramref name="walks"/>. Each body value is checked raw and JSON-decoded, so an escaped form such as
    /// <c>\u0069</c> cannot hide it. Each token is checked on its own, raw and decoded as the detector decodes a query
    /// value, so the check does not depend on the detail also echoing <c>ct=</c> or the whole link around it.
    /// </summary>
    public static void ShouldNotBeEchoedBy(IReadOnlyList<Finding> findings, params IReadOnlyList<ObservedPage>?[] walks)
    {
        string[] literals =
        [
            .. walks.SelectMany(walk => walk ?? []).SelectMany(page => StringLiteral().Matches(page.Body))
                .Where(literal => !literal.Groups["name"].Success).Select(literal => literal.Groups["text"].Value),
        ];
        string[] decoded = [.. literals.Select(Unescaped)];
        string[] values = [.. literals.Concat(decoded).Where(value => value.Length >= 3).Except(Structural, StringComparer.Ordinal)];
        string[] tokens =
        [
            .. decoded.SelectMany(url => ContinuationToken().Matches(url)).Select(match => match.Groups["token"].Value)
                .SelectMany(token => new[] { token, QueryDecoded(token) }).Where(token => token.Length > 0).Distinct(StringComparer.Ordinal),
        ];

        foreach (string detail in findings.Select(finding => finding.Detail).OfType<string>())
        {
            detail.ShouldNotContain("ct=", Case.Sensitive);
            tokens.Where(token => detail.Contains(token, StringComparison.Ordinal)).ShouldBeEmpty(detail);
            values.Where(value => detail.Contains(value, StringComparison.Ordinal)).ShouldBeEmpty(detail);
        }
    }

    // '+' is a space in a query value; it is replaced before percent-decoding, so an escaped %2B stays a literal plus.
    private static string QueryDecoded(string token) => Uri.UnescapeDataString(token.Replace('+', ' '));

    // A literal that cannot be decoded is searched as written: the reader refuses an escaped lone surrogate
    // (JsonException), and a raw one cannot even be transcoded to UTF-8 for the reader (ArgumentException).
    private static string Unescaped(string literal)
    {
        try
        {
            return JsonSerializer.Deserialize<string>($"\"{literal}\"") ?? literal;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return literal;
        }
    }

    /// <summary>
    /// Every JSON string literal in order, as its raw text between the quotes; <c>name</c> succeeds when it is a property
    /// name. Matching every literal keeps each match aligned on an opening quote.
    /// </summary>
    [GeneratedRegex(@"""(?<text>(?:[^""\\]|\\.)*)""(?<name>\s*:)?", RegexOptions.CultureInvariant)]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"[?&]ct=(?<token>[^&#]*)", RegexOptions.CultureInvariant)]
    private static partial Regex ContinuationToken();
}
