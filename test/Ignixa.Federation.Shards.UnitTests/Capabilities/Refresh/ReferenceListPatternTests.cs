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
            ["own", "F1", "own,own", "own,F1", "F1,F1", "own,own,own", "own,own,F1", "own,F1,F1", "F1,F1,F1"]
        },
        {
            3,
            ["own", "F1", "own,own", "own,F1", "F1,F1", "F1,F2", "own,own,own", "own,own,F1", "own,F1,F1", "own,F1,F2", "F1,F1,F1", "F1,F1,F2"]
        },
        {
            4,
            ["own", "F1", "own,own", "own,F1", "F1,F1", "F1,F2", "own,own,own", "own,own,F1", "own,F1,F1", "own,F1,F2", "F1,F1,F1", "F1,F1,F2", "F1,F2,F3"]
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

    [Fact]
    public void Draw_TakesDistinctOwnersForDistinctForeignParts()
    {
        ResourceKey[] own = [Key("a", "a1"), Key("a", "a2"), Key("a", "a3")];
        ResourceKey[] foreign = [Key("b", "b1"), Key("c", "c1"), Key("c", "c2"), Key("d", "d1")];
        ReferenceListPattern f1f1f2 = Pattern("F1,F1,F2");
        ReferenceListPattern f1f2f3 = Pattern("F1,F2,F3");
        ReferenceListPattern ownF1F2 = Pattern("own,F1,F2");

        f1f1f2.Draw(own, foreign).ShouldNotBeNull().Select(k => k.Id.Value).ShouldBe(["c1", "c2", "b1"]);
        f1f2f3.Draw(own, foreign).ShouldNotBeNull().Select(k => k.Shard.Value).ShouldBe(["c", "b", "d"]);
        ownF1F2.Draw(own, foreign).ShouldNotBeNull().Select(k => k.Shard.Value).ShouldBe(["a", "c", "b"]);
    }

    [Fact]
    public void Draw_IsNullWhenTheReferencesCannotSupplyTheComposition()
    {
        ResourceKey[] own = [Key("a", "a1")];
        ResourceKey[] foreign = [Key("b", "b1"), Key("b", "b2"), Key("c", "c1")];

        Pattern("own,own").Draw(own, foreign).ShouldBeNull();
        Pattern("F1,F1,F1").Draw(own, foreign).ShouldBeNull();
        Pattern("F1,F2,F3").Draw(own, foreign).ShouldBeNull();
        Pattern("F1,F1,F2").Draw(own, foreign).ShouldNotBeNull();
    }

    private static ReferenceListPattern Pattern(string label) => ReferenceListPattern.Servable(4).Single(p => p.ToString() == label);

    private static ResourceKey Key(string shard, string id) => new(ShardId.Parse(shard), Patient, ResourceId.Parse(id));
}
