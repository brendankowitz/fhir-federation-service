using System.Collections.Immutable;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// The token-arity witness rule is the one place that decides whether an owner's inventory proves an OR list arm by arm. It
/// holds exactly when the list's answer is observably exact: dropping any one arm, cutting the list short or ignoring the
/// filter each changes the answer. Enumerated over every small inventory, it equals that observable definition, holds for
/// every prefix of a witnessed list, and the search returns only lists it witnesses.
/// </summary>
public sealed class TokenListRuleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Alphabet = ["a", "b", "c"];

    [Fact]
    public void TheWitnessRule_IsExactlyTheObservableOne_OnEverySmallInventory()
    {
        int witnessed = 0;
        foreach (TokenValues[] rows in Inventories())
        {
            foreach (string[] arms in ArmLists())
            {
                bool rule = TokenListRule.IsWitnessed(arms, rows, Ct);
                rule.ShouldBe(Observable(arms, rows), Describe(arms, rows));
                if (!rule)
                {
                    continue;
                }

                witnessed++;
                for (int length = 1; length < arms.Length; length++)
                {
                    string[] prefix = arms[..length];
                    TokenListRule.IsWitnessed(prefix, rows, Ct).ShouldBeTrue($"prefix of {Describe(arms, rows)}");
                    Answer(prefix, rows).SetEquals(Answer(arms, rows)).ShouldBeFalse($"a list cut to {length} arms shows: {Describe(arms, rows)}");
                }
            }
        }

        witnessed.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// The search is complete: on every small inventory it finds a list of each length exactly when some list of that length is
    /// witnessed, so not finding one proves none exists in a complete inventory.
    /// </summary>
    [Fact]
    public void TheSearch_FindsAListExactlyWhenOneIsWitnessed()
    {
        foreach (TokenValues[] rows in Inventories())
        {
            for (int count = 1; count <= Alphabet.Length; count++)
            {
                bool exists = ArmLists().Any(arms => arms.Length == count && TokenListRule.IsWitnessed(arms, rows, Ct));
                TokenSelection selection = TokenListRule.Select(rows, count, Ct);

                selection.Bounded.ShouldBeFalse();
                (selection.Arms is not null).ShouldBe(exists, $"length {count} over {Describe([], rows)}");
            }
        }
    }

    /// <summary>
    /// The reviewer's counterexample: the value with the fewest rows, <c>a</c>, is in every row, so a search taking it first
    /// finds nothing, while <c>b</c> to <c>e</c>, each with a row of its own, and <c>{a}</c> as the control are a witness.
    /// </summary>
    [Fact]
    public void AValueInEveryRow_DoesNotHideTheWitnessOfTheOthers()
    {
        TokenValues[] rows = [Row("a"), Row("a", "b"), Row("a", "c"), Row("a", "d"), Row("a", "e")];

        TokenListRule.Find(rows, 4, Ct)!.Value.ShouldBe(["b", "c", "d", "e"]);
    }

    /// <summary>
    /// A search that reaches its work bound before deciding is a bounded miss, never proven absence; with room it finds the
    /// witness.
    /// </summary>
    [Fact]
    public void ASearchPastItsWorkBound_IsABoundedMiss_NotAbsence()
    {
        TokenValues[] rows = [Row("a"), Row("a", "b"), Row("a", "c"), Row("a", "d"), Row("a", "e")];

        TokenSelection bounded = TokenListRule.Select(rows, 4, Ct, out _, maxWork: 5);
        TokenSelection unbounded = TokenListRule.Select(rows, 4, Ct, out _);

        (bounded.Arms is null, bounded.Bounded).ShouldBe((true, true));
        (unbounded.Arms is null, unbounded.Bounded).ShouldBe((false, false));
    }

    [Fact]
    public void TheSearch_ReturnsOnlyWitnessedLists_OfTheRequestedLength()
    {
        int found = 0;
        foreach (TokenValues[] rows in Inventories())
        {
            for (int count = 1; count <= Alphabet.Length; count++)
            {
                if (TokenListRule.Find(rows, count, Ct) is { } arms)
                {
                    found++;
                    arms.Length.ShouldBe(count);
                    TokenListRule.IsWitnessed(arms, rows, Ct).ShouldBeTrue(Describe([.. arms], rows));
                }
            }
        }

        found.ShouldBeGreaterThan(0);
    }

    /// <summary>Ids are single and distinct, so a list of n arms needs n rows and one more as the excluded control.</summary>
    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(9, true)]
    public void AnIdList_NeedsOneRowPerArmAndAControl(int rows, bool found)
    {
        TokenValues[] inventory = [.. Enumerable.Range(1, rows).Select(i => Row($"id-{i}"))];

        (TokenListRule.Find(inventory, TokenListRule.Arms, Ct) is { } arms).ShouldBe(found);
    }

    [Fact]
    public void TheArms_AreTheCertifiedBoundAndOneMore() =>
        TokenListRule.Arms.ShouldBe(ReferencePathTerms.MaxTokenAlternatives + 1);

    /// <summary>A code carried only by rows that carry another arm too is no witness, but a row of its own makes it one.</summary>
    [Fact]
    public void ACodeWithoutAnExclusiveRow_IsSkipped_InFavourOfOneWithIt()
    {
        TokenValues[] rows = [Row("a", "b"), Row("b"), Row("c"), Row("d"), Row("e"), Row("f")];

        TokenListRule.IsWitnessed(["a", "b"], rows, Ct).ShouldBeFalse("a never appears without b");
        TokenListRule.IsWitnessed(["a", "c", "d", "e"], rows, Ct).ShouldBeTrue("{a,b} is exclusive for a once b is no arm, and {b} the control");
        TokenListRule.Find(rows, 4, Ct)!.Value.ShouldBe(["a", "c", "d", "e"]);
    }

    /// <summary>
    /// A backend may compare tokens without case, so a value that another row holds in another case is never an arm: its
    /// answer could include that row.
    /// </summary>
    [Fact]
    public void AValueWithACaseVariant_IsNeverAnArm()
    {
        TokenValues[] rows = [Row("a"), Row("A"), Row("b"), Row("c"), Row("d"), Row("e"), Row("f")];

        TokenListRule.IsWitnessed(["a", "b"], rows, Ct).ShouldBeFalse();
        TokenListRule.Find(rows, 4, Ct)!.Value.ShouldBe(["b", "c", "d", "e"]);
        TokenListRule.IsPlainAndUnambiguous("a", rows).ShouldBeFalse();
        TokenListRule.IsPlainAndUnambiguous("b", rows).ShouldBeTrue();
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("a,b")]
    [InlineData("a|b")]
    [InlineData("a\\b")]
    [InlineData("é")]
    [InlineData("a\n")]
    [InlineData("")]
    public void AValueThatIsNotPlain_IsNeverAnArm(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        TokenValues[] rows = [Row(value), Row("b"), Row("c"), Row("d"), Row("e"), Row("f")];

        TokenListRule.IsWitnessed([value, "b"], rows, Ct).ShouldBeFalse();
        TokenListRule.Find(rows, 4, Ct)!.Value.ShouldBe(["b", "c", "d", "e"]);
    }

    [Fact]
    public void AValueLongerThanAnId_IsNeverAnArm()
    {
        string longest = new('x', 64);
        TokenListRule.IsWitnessed([longest], [Row(longest), Row("b")], Ct).ShouldBeTrue();
        TokenListRule.IsWitnessed([longest + "x"], [Row(longest + "x"), Row("b")], Ct).ShouldBeFalse();
    }

    /// <summary>A row whose element cannot be read predictably makes every answer on the owner unpredictable.</summary>
    [Fact]
    public void AnIrregularRow_WitnessesNothing()
    {
        TokenValues[] rows = [Row("a"), Row("b"), Row("c"), Row("d"), Row("e"), new TokenValues([], Irregular: true)];

        TokenListRule.IsWitnessed(["a"], rows, Ct).ShouldBeFalse();
        TokenListRule.Find(rows, 4, Ct).ShouldBeNull();
    }

    [Fact]
    public void RepeatedArms_AreNoList() =>
        TokenListRule.IsWitnessed(["a", "a"], [Row("a"), Row("b")], Ct).ShouldBeFalse();

    /// <summary>
    /// A coding-heavy owner past the coding bound, whose every code also appears in another case in its last row, is decided
    /// before any per-value work: it witnesses nothing, and promptly.
    /// </summary>
    [Fact]
    public async Task ACodingHeavyInventory_IsSearchedPromptly()
    {
        TokenValues[] rows = HeavyInventory(rowCount: 64, codesPerRow: 4000);

        ImmutableArray<string>? found = await Task.Run(() => TokenListRule.Find(rows, TokenListRule.Arms, Ct), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        found.ShouldBeNull();
        TokenListRule.Find(rows, TokenListRule.Arms, CancellationToken.None, out long work).ShouldBeNull();
        work.ShouldBe(0, "past the bound nothing is indexed");
    }

    /// <summary>
    /// Within the coding bound the work is linear in the owner's values, case variants included: heavy rows, each of whose codes
    /// has a case variant, are indexed once, never rescanned per candidate, and never give an arm; the small rows do.
    /// </summary>
    [Fact]
    public void WithinTheBound_TheWorkIsLinearInTheValues()
    {
        TokenValues[] heavy = HeavyInventory(rowCount: 40, codesPerRow: 200);
        TokenValues[] rows = [.. heavy, Row("a"), Row("b"), Row("c"), Row("d"), Row("e")];
        long values = rows.Sum(row => (long)row.Values.Count);
        values.ShouldBeLessThanOrEqualTo(TokenListRule.MaxValues);

        ImmutableArray<string>? found = TokenListRule.Find(rows, TokenListRule.Arms, CancellationToken.None, out long work);

        found!.Value.ShouldBe(["a", "b", "c", "d"]);
        work.ShouldBeLessThanOrEqualTo((4 * values) + 1000, $"{values} values");
    }

    [Fact]
    public void PastTheCodingBound_AnOwnerWitnessesNothing()
    {
        TokenValues[] rows = [Row("a"), Row("b"), Row("c"), Row("d"), Row("e"), Row([.. Enumerable.Range(0, TokenListRule.MaxValues).Select(i => $"x{i}")])];

        TokenListRule.Find(rows, TokenListRule.Arms, Ct).ShouldBeNull();
        TokenListRule.IsWitnessed(["a"], rows, Ct).ShouldBeFalse();
        TokenListRule.IsWitnessed(["a"], rows[..^1], Ct).ShouldBeTrue();
    }

    /// <summary>A row holding more values than a real coding list is never an arm's exclusive positive, though it is answered.</summary>
    [Fact]
    public void ARowPastThePerRowBound_IsNoExclusivePositive()
    {
        TokenValues wide = Row(["a", .. Enumerable.Range(0, TokenListRule.MaxValuesPerRow).Select(i => $"w{i}")]);

        TokenListRule.IsWitnessed(["a"], [wide, Row("b")], Ct).ShouldBeFalse();
        TokenListRule.IsWitnessed(["a"], [wide, Row("a"), Row("b")], Ct).ShouldBeTrue();
        TokenListRule.Matches(["a"], wide).ShouldBeTrue();
    }

    [Fact]
    public void ACancelledSearch_Throws()
    {
        var cancelled = new CancellationToken(canceled: true);
        TokenValues[] rows = [Row("a"), Row("b")];

        Should.Throw<OperationCanceledException>(() => TokenListRule.Find(rows, 1, cancelled));
        Should.Throw<OperationCanceledException>(() => TokenListRule.IsWitnessed(["a"], rows, cancelled));
    }

    // Rows of lowercase codes, and a last row holding every one of them upper-cased, so every code has a case variant.
    private static TokenValues[] HeavyInventory(int rowCount, int codesPerRow)
    {
        TokenValues[] rows = [.. Enumerable.Range(0, rowCount - 1).Select(r => Row([.. Enumerable.Range(0, codesPerRow).Select(i => $"c{r}-{i}")]))];
        return [.. rows, Row([.. rows.SelectMany(row => row.Values).Select(code => code.ToUpperInvariant())])];
    }

    // Whether the answer to arms observably proves each of them: every arm is answered, dropping any one changes the answer, and
    // the answer is not every row, so an ignored filter shows too.
    private static bool Observable(string[] arms, TokenValues[] rows)
    {
        HashSet<int> answer = Answer(arms, rows);
        return arms.All(arm => rows.Any(row => row.Values.Contains(arm)))
            && arms.All(arm => !Answer([.. arms.Where(other => other != arm)], rows).SetEquals(answer))
            && answer.Count < rows.Length;
    }

    private static HashSet<int> Answer(string[] arms, TokenValues[] rows) =>
        [.. Enumerable.Range(0, rows.Length).Where(i => TokenListRule.Matches(arms, rows[i]))];

    // Every inventory of one to four rows, each holding any subset of the alphabet.
    private static IEnumerable<TokenValues[]> Inventories()
    {
        string[][] subsets = [.. Enumerable.Range(0, 1 << Alphabet.Length).Select(mask => Alphabet.Where((_, i) => (mask & (1 << i)) != 0).ToArray())];
        IEnumerable<TokenValues[]> level = [[]];
        for (int size = 1; size <= 4; size++)
        {
            level = [.. level.SelectMany(rows => subsets.Select(subset => (TokenValues[])[.. rows, new TokenValues(subset, Irregular: false)]))];
            foreach (TokenValues[] rows in level)
            {
                yield return rows;
            }
        }
    }

    // Every ordered list of distinct alphabet values, one to three long.
    private static IEnumerable<string[]> ArmLists()
    {
        foreach (string a in Alphabet)
        {
            yield return [a];
            foreach (string b in Alphabet.Where(b => b != a))
            {
                yield return [a, b];
                foreach (string c in Alphabet.Where(c => c != a && c != b))
                {
                    yield return [a, b, c];
                }
            }
        }
    }

    private static TokenValues Row(params string[] values) => new(values, Irregular: false);

    private static string Describe(string[] arms, TokenValues[] rows) =>
        $"arms [{string.Join(",", arms)}] over rows {string.Join(" ", rows.Select(row => "{" + string.Join(",", row.Values) + "}"))}";
}
