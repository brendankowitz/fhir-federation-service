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

        Render(Pattern("F1,F1,F2").Draw(own, foreign).Keys).ShouldBe(["b/i1", "b/i2", "c/i3"]);
        Render(Pattern("F1,F2,F3").Draw(own, foreign).Keys).ShouldBe(["b/i1", "c/i2", "d/i3"]);
        Render(Pattern("own,F1,F2").Draw(own, foreign).Keys).ShouldBe(["a/i1", "b/i2", "c/i3"]);
    }

    [Fact]
    public void Draw_NeverTakesAKeyWithoutASameIdTwinUnderAnotherBase()
    {
        ResourceKey[] own = [Key("a", "solo1"), Key("a", "solo2"), Key("a", "i1")];
        ResourceKey[] foreign = [Key("b", "i1"), Key("b", "only-b")];

        Pattern("own,own").Draw(own, foreign).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Render(Pattern("own").Draw(own, foreign).Keys).ShouldBe(["a/i1"]);
        Render(Pattern("F1").Draw(own, foreign).Keys).ShouldBe(["b/i1"]);
    }

    [Fact]
    public void Draw_NeverPutsTwoArmsOnOneId()
    {
        ResourceKey[] own = [Key("a", "i1")];
        ResourceKey[] foreign = [Key("b", "i1"), Key("c", "i1")];

        Pattern("own,F1").Draw(own, foreign).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Pattern("F1,F2").Draw(own, foreign).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
    }

    [Fact]
    public void Draw_PutsArmsOfOneGroupOnOneIdUnderDistinctOwners_AndOtherArmsOnOtherIds()
    {
        ResourceKey[] own = Under("a");
        ResourceKey[] foreign = [.. Under("b"), .. Under("c"), .. Under("d")];

        Render(Pattern("own=F1,own").Draw(own, foreign).Keys).ShouldBe(["a/i1", "b/i1", "a/i2"]);
        Render(Pattern("own=F1,F1").Draw(own, foreign).Keys).ShouldBe(["a/i1", "b/i1", "b/i2"]);
        Render(Pattern("F1=F2,F3").Draw(own, foreign).Keys).ShouldBe(["b/i1", "c/i1", "d/i2"]);
        Render(Pattern("F1=F2=F3").Draw(own, foreign).Keys).ShouldBe(["b/i1", "c/i1", "d/i1"]);
    }

    [Fact]
    public void Draw_NeedsTheSharedIdUnderEveryOwnerOfTheGroup()
    {
        ResourceKey[] own = [Key("a", "i1"), Key("a", "i2")];
        ResourceKey[] foreign = [Key("b", "i2"), Key("c", "i1")];

        Pattern("own=F1=F2").Draw(own, foreign).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Render(Pattern("own=F1").Draw(own, foreign).Keys).ShouldBe(["a/i1", "c/i1"]);
    }
    [Fact]
    public void Draw_ThatStopsAtItsChoiceBudget_IsOverBudget_NeitherAbsentNorFound()
    {
        ResourceKey[] own = [Key("a", "solo1"), Key("a", "solo2"), Key("a", "i1")];
        ResourceKey[] foreign = [Key("b", "i1"), Key("b", "only-b")];
        ResourceKey[] wide = [.. Under("b"), .. Under("c"), .. Under("d")];

        Pattern("own,own").Draw(own, foreign).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Pattern("own,own").Draw(own, foreign, choices: 1).ShouldBe((ReferenceListPattern.DrawOutcome.OverBudget, null));
        Pattern("F1,F2,F3").Draw(Under("a"), wide).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Found);
        Pattern("F1,F2,F3").Draw(Under("a"), wide, choices: 3).ShouldBe((ReferenceListPattern.DrawOutcome.OverBudget, null));
    }
    private static string[]? Render(ResourceKey[]? keys) => keys?.Select(k => $"{k.Shard.Value}/{k.Id.Value}").ToArray();
    private static ReferenceListPattern Pattern(string label) => ReferenceListPattern.Servable(4).Single(p => p.ToString() == label);

    private static ResourceKey Key(string shard, string id) => new(ShardId.Parse(shard), Patient, ResourceId.Parse(id));
}
