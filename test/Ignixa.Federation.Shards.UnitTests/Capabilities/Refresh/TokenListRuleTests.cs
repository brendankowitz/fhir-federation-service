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
    private static readonly string[] Alphabet = ["a", "b", "c"];

    [Fact]
    public void TheWitnessRule_IsExactlyTheObservableOne_OnEverySmallInventory()
    {
        int witnessed = 0;
        foreach (TokenValues[] rows in Inventories())
        {
            foreach (string[] arms in ArmLists())
            {
                bool rule = TokenListRule.IsWitnessed(arms, rows);
                rule.ShouldBe(Observable(arms, rows), Describe(arms, rows));
                if (!rule)
                {
                    continue;
                }

                witnessed++;
                for (int length = 1; length < arms.Length; length++)
                {
                    string[] prefix = arms[..length];
                    TokenListRule.IsWitnessed(prefix, rows).ShouldBeTrue($"prefix of {Describe(arms, rows)}");
                    Answer(prefix, rows).SetEquals(Answer(arms, rows)).ShouldBeFalse($"a list cut to {length} arms shows: {Describe(arms, rows)}");
                }
            }
        }

        witnessed.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void TheSearch_ReturnsOnlyWitnessedLists_OfTheRequestedLength()
    {
        int found = 0;
        foreach (TokenValues[] rows in Inventories())
        {
            for (int count = 1; count <= Alphabet.Length; count++)
            {
                if (TokenListRule.Find(rows, count) is { } arms)
                {
                    found++;
                    arms.Length.ShouldBe(count);
                    TokenListRule.IsWitnessed(arms, rows).ShouldBeTrue(Describe([.. arms], rows));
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

        (TokenListRule.Find(inventory, TokenListRule.Arms) is { } arms).ShouldBe(found);
    }

    [Fact]
    public void TheArms_AreTheCertifiedBoundAndOneMore() =>
        TokenListRule.Arms.ShouldBe(ReferencePathTerms.MaxTokenAlternatives + 1);

    /// <summary>A code carried only by rows that carry another arm too is no witness, but a row of its own makes it one.</summary>
    [Fact]
    public void ACodeWithoutAnExclusiveRow_IsSkipped_InFavourOfOneWithIt()
    {
        TokenValues[] rows = [Row("a", "b"), Row("b"), Row("c"), Row("d"), Row("e"), Row("f")];

        TokenListRule.IsWitnessed(["a", "b"], rows).ShouldBeFalse("a never appears without b");
        TokenListRule.Find(rows, 4)!.Value.ShouldBe(["b", "c", "d", "e"]);
    }

    /// <summary>
    /// A backend may compare tokens without case, so a value that another row holds in another case is never an arm: its
    /// answer could include that row.
    /// </summary>
    [Fact]
    public void AValueWithACaseVariant_IsNeverAnArm()
    {
        TokenValues[] rows = [Row("a"), Row("A"), Row("b"), Row("c"), Row("d"), Row("e"), Row("f")];

        TokenListRule.IsWitnessed(["a", "b"], rows).ShouldBeFalse();
        TokenListRule.Find(rows, 4)!.Value.ShouldBe(["b", "c", "d", "e"]);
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

        TokenListRule.IsWitnessed([value, "b"], rows).ShouldBeFalse();
        TokenListRule.Find(rows, 4)!.Value.ShouldBe(["b", "c", "d", "e"]);
    }

    [Fact]
    public void AValueLongerThanAnId_IsNeverAnArm()
    {
        string longest = new('x', 64);
        TokenListRule.IsWitnessed([longest], [Row(longest), Row("b")]).ShouldBeTrue();
        TokenListRule.IsWitnessed([longest + "x"], [Row(longest + "x"), Row("b")]).ShouldBeFalse();
    }

    /// <summary>A row whose element cannot be read predictably makes every answer on the owner unpredictable.</summary>
    [Fact]
    public void AnIrregularRow_WitnessesNothing()
    {
        TokenValues[] rows = [Row("a"), Row("b"), Row("c"), Row("d"), Row("e"), new TokenValues([], Irregular: true)];

        TokenListRule.IsWitnessed(["a"], rows).ShouldBeFalse();
        TokenListRule.Find(rows, 4).ShouldBeNull();
    }

    [Fact]
    public void RepeatedArms_AreNoList() =>
        TokenListRule.IsWitnessed(["a", "a"], [Row("a"), Row("b")]).ShouldBeFalse();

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
