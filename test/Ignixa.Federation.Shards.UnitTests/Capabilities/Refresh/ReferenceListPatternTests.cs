using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// The base compositions a reference list of up to three arms can have on the source it is sent to, given how many owners
/// the registry has: every one is verified on every source, and only these.
/// </summary>
public sealed class ReferenceListPatternTests
{
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");

    public static TheoryData<int, string[]> Registries => new()
    {
        {
            2,
            [
                "own", "F1",
                "own,own", "own,F1", "F1,F1", "own=F1",
                "own,own,own", "own,own,F1", "own,F1,F1", "F1,F1,F1", "own=F1,own", "own=F1,F1",
            ]
        },
        {
            3,
            [
                "own", "F1",
                "own,own", "own,F1", "F1,F1", "F1,F2", "own=F1", "F1=F2",
                "own,own,own", "own,own,F1", "own,F1,F1", "own,F1,F2", "F1,F1,F1", "F1,F1,F2",
                "own=F1,own", "own=F1,F1", "own=F1,F2", "F1=F2,own", "F1=F2,F1", "own=F1=F2",
            ]
        },
        {
            4,
            [
                "own", "F1",
                "own,own", "own,F1", "F1,F1", "F1,F2", "own=F1", "F1=F2",
                "own,own,own", "own,own,F1", "own,F1,F1", "own,F1,F2", "F1,F1,F1", "F1,F1,F2", "F1,F2,F3",
                "own=F1,own", "own=F1,F1", "own=F1,F2", "F1=F2,own", "F1=F2,F1", "F1=F2,F3", "own=F1=F2", "F1=F2=F3",
            ]
        },
    };
    [Theory]
    [MemberData(nameof(Registries))]
    public void EveryServableComposition_IsListedOnce_AndNoOther(int owners, string[] expected)
    {
        string[] patterns = [.. ReferenceListPattern.Servable(owners).Select(p => p.ToString())];

        patterns.ShouldBe(expected);
    }

    [Fact]
    public void AFiveOwnerRegistry_ServesNoNewCompositionOfThree()
    {
        ReferenceListPattern.Servable(5).Select(p => p.ToString()).ShouldBe(ReferenceListPattern.Servable(4).Select(p => p.ToString()));
    }

    // Three ids referenced under every owner's base: every key has a same-id twin under another base.
    private static ResourceKey[] Under(string shard) => [Key(shard, "i1"), Key(shard, "i2"), Key(shard, "i3")];

    [Fact]
    public void Draw_TakesDistinctOwnersForDistinctForeignParts_AndDistinctIds()
    {
        ResourceKey[] own = Under("a");
        ResourceKey[] foreign = [.. Under("b"), .. Under("c"), .. Under("d")];

        Render(Pattern("F1,F1,F2").Draw(own, foreign, As("b", "c")).Keys).ShouldBe(["b/i1", "b/i2", "c/i3"]);
        Render(Pattern("F1,F2,F3").Draw(own, foreign, As("b", "c", "d")).Keys).ShouldBe(["b/i1", "c/i2", "d/i3"]);
        Render(Pattern("own,F1,F2").Draw(own, foreign, As("b", "c")).Keys).ShouldBe(["a/i1", "b/i2", "c/i3"]);
    }

    [Fact]
    public void Draw_NeverTakesAKeyWithoutASameIdTwinUnderAnotherBase()
    {
        ResourceKey[] own = [Key("a", "solo1"), Key("a", "solo2"), Key("a", "i1")];
        ResourceKey[] foreign = [Key("b", "i1"), Key("b", "only-b")];

        Pattern("own,own").Draw(own, foreign, As()).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Render(Pattern("own").Draw(own, foreign, As()).Keys).ShouldBe(["a/i1"]);
        Render(Pattern("F1").Draw(own, foreign, As("b")).Keys).ShouldBe(["b/i1"]);
    }

    [Fact]
    public void Draw_NeverPutsTwoArmsOnOneId()
    {
        ResourceKey[] own = [Key("a", "i1")];
        ResourceKey[] foreign = [Key("b", "i1"), Key("c", "i1")];

        Pattern("own,F1").Draw(own, foreign, As("b")).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Pattern("F1,F2").Draw(own, foreign, As("b", "c")).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
    }

    [Fact]
    public void Draw_PutsArmsOfOneGroupOnOneIdUnderDistinctOwners_AndOtherArmsOnOtherIds()
    {
        ResourceKey[] own = Under("a");
        ResourceKey[] foreign = [.. Under("b"), .. Under("c"), .. Under("d")];

        Render(Pattern("own=F1,own").Draw(own, foreign, As("b")).Keys).ShouldBe(["a/i1", "b/i1", "a/i2"]);
        Render(Pattern("own=F1,F1").Draw(own, foreign, As("b")).Keys).ShouldBe(["a/i1", "b/i1", "b/i2"]);
        Render(Pattern("F1=F2,F3").Draw(own, foreign, As("b", "c", "d")).Keys).ShouldBe(["b/i1", "c/i1", "d/i2"]);
        Render(Pattern("F1=F2=F3").Draw(own, foreign, As("b", "c", "d")).Keys).ShouldBe(["b/i1", "c/i1", "d/i1"]);
    }

    [Fact]
    public void Draw_NeedsTheSharedIdUnderEveryOwnerOfTheGroup()
    {
        ResourceKey[] own = [Key("a", "i1"), Key("a", "i2")];
        ResourceKey[] foreign = [Key("b", "i2"), Key("c", "i1"), Key("d", "i1")];

        Render(Pattern("own=F1=F2", owners: 3).Draw(own, foreign, As("c", "d")).Keys).ShouldBe(["a/i1", "c/i1", "d/i1"]);
        Pattern("own=F1=F2", owners: 3).Draw(own, [Key("b", "i2"), Key("c", "i1")], As("b", "c")).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
    }

    /// <summary>
    /// A group that leaves out a registered owner needs its id referenced under a base it leaves out, the row the list must
    /// exclude; a group naming every registered owner needs none.
    /// </summary>
    [Fact]
    public void Draw_NeedsAnExcludedSameIdRowUnderABaseAGroupLeavesOut()
    {
        ResourceKey[] own = [Key("a", "i2"), Key("a", "i3")];
        ResourceKey[] onlyTwo = [Key("b", "aa"), Key("c", "aa"), Key("b", "i2"), Key("c", "i3")];

        Pattern("F1=F2", owners: 3).Draw(own, onlyTwo, As("b", "c")).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Render(Pattern("F1=F2", owners: 3).Draw([.. own, Key("a", "aa")], onlyTwo, As("b", "c")).Keys).ShouldBe(["b/aa", "c/aa"]);
        Render(Pattern("own=F1", owners: 2).Draw([Key("a", "aa")], [Key("b", "aa")], As("b")).Keys).ShouldBe(["a/aa", "b/aa"]);
        Pattern("own=F1", owners: 3).Draw([Key("a", "aa")], [Key("b", "aa")], As("b")).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
    }
    [Fact]
    public void Draw_ThatStopsAtItsChoiceBudget_IsOverBudget_NeitherAbsentNorFound()
    {
        ResourceKey[] own = [Key("a", "solo1"), Key("a", "solo2"), Key("a", "i1")];
        ResourceKey[] foreign = [Key("b", "i1"), Key("b", "only-b")];
        ResourceKey[] wide = [.. Under("b"), .. Under("c"), .. Under("d")];

        Pattern("own,own").Draw(own, foreign, As()).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Pattern("own,own").Draw(own, foreign, As(), choices: 1).ShouldBe((ReferenceListPattern.DrawOutcome.OverBudget, null));
        Pattern("F1,F2,F3").Draw(Under("a"), wide, As("b", "c", "d")).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Found);
        Pattern("F1,F2,F3").Draw(Under("a"), wide, As("b", "c", "d"), choices: 3).ShouldBe((ReferenceListPattern.DrawOutcome.OverBudget, null));
    }
    /// <summary>
    /// Every concrete assignment of other owners is listed once: shapes naming one other owner get one per other owner, and
    /// assignments giving every group the same owners, such as F1,F2 as b,c and as c,b, are one.
    /// </summary>
    [Fact]
    public void Assignments_ListEveryConcreteCompositionOnce()
    {
        ShardId[] others = As("b", "c", "d");

        Pattern("F1,F1").Assignments(others).Select(a => Pattern("F1,F1").Describe(a)).ShouldBe(["F1,F1 (b,b)", "F1,F1 (c,c)", "F1,F1 (d,d)"]);
        Pattern("F1,F2").Assignments(others).Count().ShouldBe(3);
        Pattern("F1,F1,F2").Assignments(others).Count().ShouldBe(6);
        Pattern("F1,F2,F3").Assignments(others).Count().ShouldBe(1);
        Pattern("own=F1,F2").Assignments(others).Count().ShouldBe(6);
        Pattern("own,own").Assignments(others).ShouldHaveSingleItem().ShouldBeEmpty();
    }

    /// <summary>
    /// Shard ids may contain the label's own separators. Owners <c>a</c>, <c>a,a</c> and <c>a,a,a</c> are three distinct
    /// owners, so every ordered choice of F1 and F2 is its own composition of <c>F1,F1,F2</c>, though some print alike.
    /// </summary>
    [Fact]
    public void Assignments_AreDistinguishedStructurally_NotByTheirLabels()
    {
        ShardId[] others = As("a", "a,a", "a,a,a");

        IReadOnlyList<ShardId>[] assignments = [.. Pattern("F1,F1,F2").Assignments(others)];

        assignments.Select(a => string.Join('|', a.Select(s => s.Value))).ShouldBe(
            ["a|a,a", "a|a,a,a", "a,a|a", "a,a|a,a,a", "a,a,a|a", "a,a,a|a,a"], ignoreOrder: true);
        Pattern("F1=F2").Assignments(others).Count().ShouldBe(3);
    }

    /// <summary>A shape drawn for one other owner never takes another's keys: each assignment is its own composition.</summary>
    [Fact]
    public void Draw_TakesTheAssignedOwnersKeysOnly()
    {
        ResourceKey[] own = Under("a");
        ResourceKey[] foreign = [.. Under("b"), Key("c", "i1")];

        Render(Pattern("F1,F1").Draw(own, foreign, As("b")).Keys).ShouldBe(["b/i1", "b/i2"]);
        Pattern("F1,F1").Draw(own, foreign, As("c")).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
    }

    /// <summary>
    /// Assignments are produced one at a time: taking the first reads only the owners it names, however many owners the
    /// registry has, so a caller that stops early does no further work.
    /// </summary>
    [Fact]
    public void Assignments_AreProducedLazily()
    {
        var others = new CountingOwners(50);

        Pattern("F1,F2,F3").Assignments(others).First().Count.ShouldBe(3);

        others.Reads.ShouldBeLessThan(10);
    }

    /// <summary>
    /// A cancelled run deadline stops the drawing before any draw, reported as running out rather than absence; a caller's
    /// cancellation propagates instead.
    /// </summary>
    [Fact]
    public void DrawEvery_StopsAtTheDeadline_AndPropagatesTheCallersCancellation()
    {
        IReadOnlyList<ReferenceListPattern> patterns = ReferenceListPattern.Servable(4);
        using var deadline = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        deadline.Cancel();

        ReferenceListPattern.Draws drawn = ReferenceListPattern.DrawEvery(patterns, Under("a"), [.. Under("b"), .. Under("c"), .. Under("d")], As("b", "c", "d"), conclusive: true, caller.Token, deadline.Token);

        drawn.ShouldBe(new ReferenceListPattern.Draws(null, null, RanOut: true));
        caller.Cancel();
        Should.Throw<OperationCanceledException>(() => ReferenceListPattern.DrawEvery(patterns, Under("a"), Under("b"), As("b", "c", "d"), conclusive: true, caller.Token, deadline.Token));
    }

    /// <summary>
    /// On a source whose inventory was read to its end, the first assignment no list can be drawn for proves the set absent
    /// and ends the drawing; on a prefix it ends the drawing too, proving nothing. Every assignment drawn gives the lists.
    /// </summary>
    [Fact]
    public void DrawEvery_EndsAtTheFirstMissingAssignment()
    {
        IReadOnlyList<ReferenceListPattern> patterns = ReferenceListPattern.Servable(3);
        ResourceKey[] own = Under("a");
        ResourceKey[] onlyB = Under("b");

        ReferenceListPattern.DrawEvery(patterns, own, onlyB, As("b", "c"), conclusive: true, CancellationToken.None, CancellationToken.None)
            .ShouldBe(new ReferenceListPattern.Draws(null, "F1 (c)", RanOut: false));
        ReferenceListPattern.DrawEvery(patterns, own, onlyB, As("b", "c"), conclusive: false, CancellationToken.None, CancellationToken.None)
            .ShouldBe(new ReferenceListPattern.Draws(null, null, RanOut: false));
        ReferenceListPattern.DrawEvery(patterns, own, [.. onlyB, .. Under("c")], As("b", "c"), conclusive: true, CancellationToken.None, CancellationToken.None)
            .Lists.ShouldNotBeNull().Count.ShouldBeGreaterThan(patterns.Count);
    }

    // Other owners that count how often an owner is read.
    private sealed class CountingOwners(int count) : IReadOnlyList<ShardId>
    {
        public int Reads { get; private set; }

        public int Count => count;

        public ShardId this[int index]
        {
            get
            {
                Reads++;
                return ShardId.Parse($"o{index}");
            }
        }

        public IEnumerator<ShardId> GetEnumerator() => Enumerable.Range(0, count).Select(i => this[i]).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    private static ShardId[] As(params string[] shards) => [.. shards.Select(ShardId.Parse)];
    private static string[]? Render(ResourceKey[]? keys) => keys?.Select(k => $"{k.Shard.Value}/{k.Id.Value}").ToArray();
    private static ReferenceListPattern Pattern(string label, int owners = 4) => ReferenceListPattern.Servable(owners).Single(p => p.ToString() == label);

    private static ResourceKey Key(string shard, string id) => new(ShardId.Parse(shard), Patient, ResourceId.Parse(id));
}
