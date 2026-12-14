using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// One token parameter the token-arity certification proves OR lists on, and how a stored row's values for it are read.
/// </summary>
/// <param name="Type">The resource type searched.</param>
/// <param name="Code">The token parameter's code.</param>
internal sealed record TokenParameter(ResourceType Type, string Code)
{
    /// <summary>
    /// Every token parameter the full view publishes: the Patient and Observation <c>_id</c>, which clients and the generated
    /// include and reverse-chain fetches send, and the Observation <c>code</c>.
    /// </summary>
    public static ImmutableArray<TokenParameter> All { get; } =
    [
        new(ReferencePathTerms.PatientType, "_id"),
        new(ReferencePathTerms.ObservationType, "_id"),
        new(ReferencePathTerms.ObservationType, "code"),
    ];

    /// <summary>Gets the fixed label that names this parameter's missing witness or failed probe; never a value.</summary>
    public string Label => $"token-list {Type.Value}.{Code}";

    /// <summary>The values a token search on this parameter matches in <paramref name="row"/>.</summary>
    public TokenValues Read(ReferenceRow row) =>
        Code == "_id" ? new TokenValues([row.Id], Irregular: false) : new TokenValues(row.Codes, row.CodesIrregular);
}

/// <summary>The values one stored row holds for a token parameter.</summary>
/// <param name="Values">The values, compared ordinally.</param>
/// <param name="Irregular">Whether the row stores the element in a shape whose token match cannot be predicted.</param>
internal readonly record struct TokenValues(IReadOnlyList<string> Values, bool Irregular);

/// <summary>One owner's arms for one token parameter: every prefix of them is probed as an OR list.</summary>
/// <param name="Owner">The owner whose inventory holds the rows.</param>
/// <param name="Parameter">The token parameter.</param>
/// <param name="Arms">
/// <see cref="TokenListRule.Arms"/> values, in probe order, that satisfy <see cref="TokenListRule.IsWitnessed"/> on the owner.
/// </param>
internal sealed record TokenListWitness(ShardDescriptor Owner, TokenParameter Parameter, ImmutableArray<string> Arms);

/// <summary>
/// The token-arity witness rule, in one place: what an owner's complete inventory must hold for an OR list on one token
/// parameter to prove every arm, and its deterministic search.
/// </summary>
/// <remarks>
/// <para>A list of arms is witnessed when every arm is a plain value (ASCII letters, digits, <c>-</c> and <c>.</c>, at most
/// 64), the arms are distinct, no row stores the parameter in an unpredictable shape, no row holds a value that differs
/// from an arm only in case (so a case-insensitive backend answers as an ordinal one), every arm has an exclusive physical
/// positive (a row matching it and no other arm) and some row matches no arm (an excluded control). Then the answer to the
/// list is exactly the rows matching any arm, and it changes if any one arm is dropped (its exclusive row goes), if the
/// list is cut short (a later arm's exclusive row goes) or if the filter is ignored (the control comes back). The rule
/// holds for every prefix of a witnessed list, so its prefixes, arities one to <see cref="ReferencePathTerms.MaxTokenAlternatives"/>
/// and the one-longer control, are all witnessed by it.</para>
/// <para>The search is deterministic and greedy: rows with fewer values first, then in inventory order, each giving its
/// first usable value as an arm while it keeps every chosen arm's exclusive row. It is sound (it returns only witnessed
/// lists) but not complete; not finding a list keeps the narrower view, never a refusal.</para>
/// </remarks>
internal static partial class TokenListRule
{
    /// <summary>The arms one witness holds: the certified bound and one more, the control that a dropped last arm shows.</summary>
    public const int Arms = ReferencePathTerms.MaxTokenAlternatives + 1;

    /// <summary>Whether <paramref name="arms"/> is witnessed by <paramref name="rows"/>, every row of one owner's complete inventory.</summary>
    public static bool IsWitnessed(IReadOnlyList<string> arms, IReadOnlyList<TokenValues> rows)
    {
        if (arms.Count == 0
            || arms.Distinct(StringComparer.Ordinal).Count() != arms.Count
            || !arms.All(IsPlain)
            || rows.Any(row => row.Irregular)
            || rows.Any(row => row.Values.Any(value => arms.Any(arm => !string.Equals(arm, value, StringComparison.Ordinal) && string.Equals(arm, value, StringComparison.OrdinalIgnoreCase)))))
        {
            return false;
        }

        var armSet = new HashSet<string>(arms, StringComparer.Ordinal);
        List<HashSet<string>> matched = [.. rows.Select(row => row.Values.Where(armSet.Contains).ToHashSet(StringComparer.Ordinal))];
        return arms.All(arm => matched.Any(hit => hit.Count == 1 && hit.Contains(arm)))
            && matched.Any(hit => hit.Count == 0);
    }

    /// <summary>Whether a row holding <paramref name="values"/> is in the answer to <paramref name="arms"/>.</summary>
    public static bool Matches(IReadOnlyList<string> arms, TokenValues values) => values.Values.Any(value => arms.Contains(value, StringComparer.Ordinal));

    /// <summary>The first list of <paramref name="count"/> arms the greedy search finds witnessed, or <see langword="null"/>.</summary>
    public static ImmutableArray<string>? Find(IReadOnlyList<TokenValues> rows, int count)
    {
        if (rows.Any(row => row.Irregular))
        {
            return null;
        }

        var arms = new List<string>();
        var exclusive = new List<HashSet<string>>();
        foreach (TokenValues row in rows.OrderBy(row => row.Values.Count))
        {
            if (arms.Count == count)
            {
                break;
            }

            var values = row.Values.ToHashSet(StringComparer.Ordinal);
            if (arms.Any(values.Contains))
            {
                continue;
            }

            // A value already in a chosen arm's exclusive row would take that exclusivity away.
            string? arm = row.Values.FirstOrDefault(value =>
                IsPlain(value) && !exclusive.Any(other => other.Contains(value)) && !CaseVariantIn(value, rows));
            if (arm is not null)
            {
                arms.Add(arm);
                exclusive.Add(values);
            }
        }

        return arms.Count == count && IsWitnessed(arms, rows) ? [.. arms] : null;
    }

    /// <summary>Whether <paramref name="value"/> is plain and no row of <paramref name="rows"/> holds a case variant of it.</summary>
    public static bool IsPlainAndUnambiguous(string value, IReadOnlyList<TokenValues> rows) => IsPlain(value) && !CaseVariantIn(value, rows);

    private static bool CaseVariantIn(string value, IReadOnlyList<TokenValues> rows) =>
        rows.Any(row => row.Values.Any(other => !string.Equals(other, value, StringComparison.Ordinal) && string.Equals(other, value, StringComparison.OrdinalIgnoreCase)));

    private static bool IsPlain(string value) => PlainValue().IsMatch(value);

    [GeneratedRegex("^[A-Za-z0-9.-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainValue();
}
