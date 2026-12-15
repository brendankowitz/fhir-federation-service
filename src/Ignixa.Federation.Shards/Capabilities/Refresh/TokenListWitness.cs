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

/// <summary>What the witness search concluded for one parameter on one owner.</summary>
/// <param name="Arms">The arms found, or <see langword="null"/> when none were.</param>
/// <param name="Bounded">
/// Whether the search stopped at its work bound before deciding: no list was found, but none is proven absent either.
/// </param>
internal readonly record struct TokenSelection(ImmutableArray<string>? Arms, bool Bounded);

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
/// <para>The search is exact and deterministic: depth-first over the rows that can be exclusive positives, in inventory
/// order, it tries every set of distinct rows and every control row, so it finds a witnessed list exactly when one exists
/// (the first in row order); an exhaustive miss over a complete inventory proves the witness absent. Its work is bounded by
/// <see cref="MaxSelectionWork"/>; a search that reaches the bound first stops undecided (<see cref="TokenSelection.Bounded"/>),
/// which is reported as a bounded miss, never as absence.</para>
/// <para><b>Bounds.</b> Case variants are indexed once, case-folded, so the rule and the case index do work linear in the
/// owner's values; the exact selection is combinatorial in the eligible rows and capped by <see cref="MaxSelectionWork"/>. An owner holding more than <see cref="MaxValues"/> values for the parameter witnesses nothing, and a
/// row holding more than <see cref="MaxValuesPerRow"/> is never an arm's exclusive positive (it still counts in every
/// answer and may be the excluded control); both are decided before any per-value work. The cancellation token is
/// observed at every row and, during the selection, every 4,096 steps.</para>
/// </remarks>
internal static partial class TokenListRule
{
    /// <summary>The arms one witness holds: the certified bound and one more, the control that a dropped last arm shows.</summary>
    public const int Arms = ReferencePathTerms.MaxTokenAlternatives + 1;

    /// <summary>
    /// The most values one owner may hold for a parameter and still witness it: 64 inventoried rows of up to 256 codings each.
    /// Real Observations carry a handful of codings; past this the owner keeps the narrower view.
    /// </summary>
    public const int MaxValues = 16_384;

    /// <summary>The most values a row may hold and still be an arm's exclusive positive; real codings number a few.</summary>
    public const int MaxValuesPerRow = 16;

    /// <summary>
    /// The most steps one exact search may take (row extensions, candidate updates and control checks) before it stops
    /// undecided. Over at most 64 inventoried rows the search is bounded anyway, by the 4-row subsets of the eligible rows times
    /// a control scan; this keeps even an adversarial inventory to a few million steps.
    /// </summary>
    public const long MaxSelectionWork = 4_000_000;

    /// <summary>Whether <paramref name="arms"/> is witnessed by <paramref name="rows"/>, every row of one owner's complete inventory.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static bool IsWitnessed(IReadOnlyList<string> arms, IReadOnlyList<TokenValues> rows, CancellationToken cancellationToken = default)
    {
        long work = 0;
        return Witnessed(arms, rows, Index(rows, cancellationToken, ref work), cancellationToken, ref work);
    }

    /// <summary>Whether a row holding <paramref name="values"/> is in the answer to <paramref name="arms"/>.</summary>
    public static bool Matches(IReadOnlyList<string> arms, TokenValues values) => values.Values.Any(value => arms.Contains(value, StringComparer.Ordinal));

    /// <summary>
    /// The first list of <paramref name="count"/> arms the exact search finds witnessed (rows in inventory order), none when it
    /// proves no list exists, or none and <see cref="TokenSelection.Bounded"/> when it reached <see cref="MaxSelectionWork"/> first.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static TokenSelection Select(IReadOnlyList<TokenValues> rows, int count, CancellationToken cancellationToken = default) =>
        Select(rows, count, cancellationToken, out _);

    /// <summary>The arms <see cref="Select(IReadOnlyList{TokenValues}, int, CancellationToken)"/> finds, or <see langword="null"/>.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static ImmutableArray<string>? Find(IReadOnlyList<TokenValues> rows, int count, CancellationToken cancellationToken = default) =>
        Select(rows, count, cancellationToken, out _).Arms;

    /// <summary>As <see cref="Find(IReadOnlyList{TokenValues}, int, CancellationToken)"/>, counting the work it did.</summary>
    internal static ImmutableArray<string>? Find(IReadOnlyList<TokenValues> rows, int count, CancellationToken cancellationToken, out long work) =>
        Select(rows, count, cancellationToken, out work).Arms;

    /// <summary>As <see cref="Select(IReadOnlyList{TokenValues}, int, CancellationToken)"/>, counting the work it did, under <paramref name="maxWork"/>.</summary>
    internal static TokenSelection Select(IReadOnlyList<TokenValues> rows, int count, CancellationToken cancellationToken, out long work, long maxWork = MaxSelectionWork)
    {
        work = 0;
        if (Index(rows, cancellationToken, ref work) is not { } index)
        {
            return new TokenSelection(null, Bounded: false);
        }

        // Every row's values, and the rows that can be an arm's exclusive positive with their usable values in stored order.
        HashSet<string>[] values = [.. rows.Select(row => row.Values.ToHashSet(StringComparer.Ordinal))];
        var eligible = new List<(int Row, string[] Usable)>();
        for (int i = 0; i < rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            work += rows[i].Values.Count;
            if (rows[i].Values.Count <= MaxValuesPerRow
                && rows[i].Values.Where(value => IsPlain(value) && !index.Ambiguous(value)).Distinct(StringComparer.Ordinal).ToArray() is { Length: > 0 } usable)
            {
                eligible.Add((i, usable));
            }
        }

        var search = new ExactSearch(values, eligible, count, maxWork, cancellationToken);
        ImmutableArray<string>? arms = search.Extend(0, 0);
        work += search.Work;
        if (search.Bounded)
        {
            return new TokenSelection(null, Bounded: true);
        }

        if (arms is { } found && !Witnessed(found, rows, index, cancellationToken, ref work))
        {
            throw new InvalidOperationException("The exact search returned a list the witness rule does not hold.");
        }

        return new TokenSelection(arms, Bounded: false);
    }

    /// <summary>Whether <paramref name="value"/> is plain and no row of <paramref name="rows"/> holds a case variant of it.</summary>
    public static bool IsPlainAndUnambiguous(string value, IReadOnlyList<TokenValues> rows) =>
        IndexOf(rows, CancellationToken.None) is { } index && index.IsPlainAndUnambiguous(value);

    /// <summary>
    /// The case index of <paramref name="rows"/>, built once so a caller asking about many values reuses it; <see langword="null"/>
    /// when a row is irregular or the rows hold more than <see cref="MaxValues"/> values.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static CaseIndex? IndexOf(IReadOnlyList<TokenValues> rows, CancellationToken cancellationToken)
    {
        long work = 0;
        return Index(rows, cancellationToken, ref work);
    }

    private static bool Witnessed(IReadOnlyList<string> arms, IReadOnlyList<TokenValues> rows, CaseIndex? index, CancellationToken cancellationToken, ref long work)
    {
        if (index is null
            || arms.Count == 0
            || arms.Distinct(StringComparer.Ordinal).Count() != arms.Count
            || !arms.All(IsPlain)
            || arms.Any(index.Ambiguous))
        {
            return false;
        }

        var armSet = new HashSet<string>(arms, StringComparer.Ordinal);
        var positives = new HashSet<string>(StringComparer.Ordinal);
        bool control = false;
        foreach (TokenValues row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            work += row.Values.Count;
            string[] hits = [.. row.Values.Where(armSet.Contains).Distinct(StringComparer.Ordinal)];
            if (hits.Length == 0)
            {
                control = true;
            }
            else if (hits.Length == 1 && row.Values.Count <= MaxValuesPerRow)
            {
                positives.Add(hits[0]);
            }
        }

        return control && positives.Count == arms.Count;
    }

    // Every value the rows hold, case-folded, with whether it is spelled in more than one case; null when a row is irregular
    // or the rows hold more than MaxValues values, checked before any value is indexed.
    private static CaseIndex? Index(IReadOnlyList<TokenValues> rows, CancellationToken cancellationToken, ref long work)
    {
        if (rows.Any(row => row.Irregular) || rows.Sum(row => (long)row.Values.Count) > MaxValues)
        {
            return null;
        }

        var spellings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (TokenValues row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            work += row.Values.Count;
            foreach (string value in row.Values)
            {
                if (!spellings.TryAdd(value, value) && spellings[value] is { } known && !string.Equals(known, value, StringComparison.Ordinal))
                {
                    spellings[value] = null;
                }
            }
        }

        return new CaseIndex(spellings);
    }

    private static bool IsPlain(string value) => PlainValue().IsMatch(value);

    [GeneratedRegex("^[A-Za-z0-9.-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainValue();

    // The exact search: depth-first over eligible rows in inventory order, choosing count distinct exclusive-positive rows. Each
    // chosen row keeps the usable values no other chosen row holds; a row whose own set, or any earlier row's, would become
    // empty is skipped, which loses nothing since adding rows only shrinks the sets. With count rows chosen, any other row that
    // leaves every chosen row a value it does not hold is the excluded control, and those values are the arms. Every choice is
    // tried before the search reports none, so it is complete; it stops undecided past its work bound.
    private sealed class ExactSearch(
        HashSet<string>[] values, List<(int Row, string[] Usable)> eligible, int count, long maxWork, CancellationToken cancellationToken)
    {
        private readonly int[] _rows = new int[count];
        private readonly List<string>[] _candidates = new List<string>[count];

        public long Work { get; private set; }

        public bool Bounded { get; private set; }

        public ImmutableArray<string>? Extend(int depth, int from)
        {
            if (depth == count)
            {
                return Control();
            }

            for (int e = from; e < eligible.Count; e++)
            {
                (int row, string[] usable) = eligible[e];
                if (!Charge(1 + usable.Length + (depth * MaxValuesPerRow)))
                {
                    return null;
                }

                List<string> own = [.. usable.Where(value => !Enumerable.Range(0, depth).Any(i => values[_rows[i]].Contains(value)))];
                List<string>[] narrowed = [.. Enumerable.Range(0, depth).Select(i => _candidates[i].Where(value => !values[row].Contains(value)).ToList())];
                if (own.Count == 0 || narrowed.Any(candidates => candidates.Count == 0))
                {
                    continue;
                }

                List<string>[] saved = [.. _candidates[..depth]];
                narrowed.CopyTo(_candidates, 0);
                _rows[depth] = row;
                _candidates[depth] = own;
                if (Extend(depth + 1, e + 1) is { } found)
                {
                    return found;
                }

                saved.CopyTo(_candidates, 0);
                if (Bounded)
                {
                    return null;
                }
            }

            return null;
        }

        // The arms when some row outside the chosen ones leaves each chosen row a candidate it does not hold.
        private ImmutableArray<string>? Control()
        {
            for (int k = 0; k < values.Length; k++)
            {
                if (!Charge(count))
                {
                    return null;
                }

                if (Array.IndexOf(_rows, k) >= 0)
                {
                    continue;
                }

                string?[] arms = [.. _candidates.Select(candidates => candidates.FirstOrDefault(value => !values[k].Contains(value)))];
                if (arms.All(arm => arm is not null))
                {
                    return [.. arms!];
                }
            }

            return null;
        }

        private bool Charge(long steps)
        {
            Work += steps;
            if (Work > maxWork)
            {
                Bounded = true;
                return false;
            }

            if ((Work & 0xFFF) < steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            return true;
        }
    }

    /// <summary>Each case-folded value of some rows and its one ordinal spelling; a value is ambiguous when they hold it in another case.</summary>
    internal sealed class CaseIndex(Dictionary<string, string?> spellings)
    {
        /// <summary>Whether <paramref name="value"/> is plain and the indexed rows hold no case variant of it.</summary>
        public bool IsPlainAndUnambiguous(string value) => IsPlain(value) && !Ambiguous(value);

        public bool Ambiguous(string value) =>
            spellings.TryGetValue(value, out string? spelling) && !string.Equals(spelling, value, StringComparison.Ordinal);
    }
}
