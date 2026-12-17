using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The provisioned namespace a placement key is drawn from, such as a tenant or partition name. Compared ordinally and
/// case-sensitively.
/// </summary>
/// <remarks>
/// Restricted to 1-64 ASCII letters, digits, <c>.</c>, <c>_</c> and <c>-</c> so that the persisted key bytes are the
/// same on every node and never depend on Unicode normalisation.
/// </remarks>
public sealed partial record PlacementScope
{
    private PlacementScope(string value) => Value = value;

    /// <summary>Gets the scope text.</summary>
    public string Value { get; }

    /// <summary>Parses a placement scope.</summary>
    /// <param name="value">The scope text.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="ArgumentException"><paramref name="value"/> is null or outside the provisioned alphabet.</exception>
    public static PlacementScope Parse(string value)
    {
        return TryParse(value, out PlacementScope? scope)
            ? scope
            : throw new ArgumentException("Invalid placement scope: must be 1-64 ASCII letters, digits, '.', '_' or '-'.", nameof(value));
    }

    /// <summary>Tries to parse a placement scope.</summary>
    /// <param name="value">The scope text.</param>
    /// <param name="result">The scope, when <paramref name="value"/> is valid.</param>
    /// <returns><see langword="true"/> when <paramref name="value"/> is valid.</returns>
    public static bool TryParse([NotNullWhen(true)] string? value, [NotNullWhen(true)] out PlacementScope? result)
    {
        result = value is not null && Pattern().IsMatch(value) ? new PlacementScope(value) : null;
        return result is not null;
    }

    /// <inheritdoc/>
    public override string ToString() => Value;

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
