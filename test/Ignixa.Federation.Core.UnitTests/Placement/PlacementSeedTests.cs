using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class PlacementSeedTests
{
    // Golden values computed independently: bucket = first two bytes of SHA-256(key bytes); each alias scores
    // SHA-256(frame("IPS1", bucket, alias)); the greatest unsigned score wins. The seed is a compatibility contract.
    public static TheoryData<PlacementKey, ushort, string> Goldens => new()
    {
        { Partition("east"), 0xd0c5, "k7q2" },
        { Partition("west"), 0x23b7, "p9xm" },
        { Partition("East"), 0x6ee8, "r3vd" },
        { PlacementKeyTests.Resource("east", "Patient", "A1"), 0xa2b2, "p9xm" },
        { PlacementKeyTests.Resource("east", "Patient", "a1"), 0x7f8f, "p9xm" },
        { PlacementKeyTests.Resource("west", "Patient", "A1"), 0xda78, "r3vd" },
        { PlacementKeyTests.Resource("east", "Practitioner", "."), 0x4af0, "r3vd" },
        { PlacementKeyTests.Resource("east", "Practitioner", ".."), 0x9fcb, "p9xm" },
        { Partition("tenant-001"), 0x83a0, "p9xm" },
        { Partition("tenant-002"), 0x20e7, "k7q2" },
        { Partition("tenant-003"), 0x16b0, "p9xm" },
        { Partition("tenant-004"), 0xe105, "p9xm" },
    };

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Bucket_IsTheFirstTwoBytesOfTheKeyDigest(PlacementKey key, ushort bucket, string winner)
    {
        _ = winner;
        PlacementSeed.Bucket(key).ShouldBe(bucket);
    }

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Propose_ReturnsTheHighestScoringAlias(PlacementKey key, ushort bucket, string winner)
    {
        _ = bucket;
        PlacementSeed.Propose(key, ThreeShards()).ShouldBe(ShardAlias.Parse(winner));
    }

    [Fact]
    public void Propose_IsDeterministic()
    {
        ShardRegistry registry = ThreeShards();
        PlacementKey key = Partition("tenant-001");

        PlacementSeed.Propose(key, registry).ShouldBe(PlacementSeed.Propose(key, ThreeShards()));
    }

    [Fact]
    public void Propose_DoesNotDependOnRegistryOrder()
    {
        ShardRegistry forward = TestShards.Create(TestShards.East(), TestShards.West(), North());
        ShardRegistry reversed = TestShards.Create(North(), TestShards.West(), TestShards.East());

        foreach (PlacementKey key in ManyKeys())
        {
            PlacementSeed.Propose(key, reversed).ShouldBe(PlacementSeed.Propose(key, forward));
        }
    }

    [Fact]
    public void Propose_DependsOnlyOnAliases_NotOnShardIdsOrUrls()
    {
        ShardRegistry renamed = TestShards.Create(
            TestShards.Shard("alpha", "k7q2", "https://alpha.example/r4"),
            TestShards.Shard("beta", "p9xm", "https://beta.example/r4"),
            TestShards.Shard("gamma", "r3vd", "https://gamma.example/r4"));

        foreach (PlacementKey key in ManyKeys())
        {
            PlacementSeed.Propose(key, renamed).ShouldBe(PlacementSeed.Propose(key, ThreeShards()));
        }
    }

    [Fact]
    public void Propose_SpreadsKeysAcrossEveryShard()
    {
        var winners = ManyKeys().Select(key => PlacementSeed.Propose(key, ThreeShards()).Value).ToList();

        winners.Count(alias => alias == "k7q2").ShouldBe(97);
        winners.Count(alias => alias == "p9xm").ShouldBe(95);
        winners.Count(alias => alias == "r3vd").ShouldBe(108);
    }

    [Fact]
    public void AddingAShard_MovesKeysOnlyToTheNewShard()
    {
        ShardRegistry before = TestShards.Create(TestShards.East(), TestShards.West());
        ShardRegistry after = ThreeShards();
        int moved = 0;

        foreach (PlacementKey key in ManyKeys())
        {
            ShardAlias previous = PlacementSeed.Propose(key, before);
            ShardAlias next = PlacementSeed.Propose(key, after);
            if (next != previous)
            {
                next.ShouldBe(ShardAlias.Parse("r3vd"));
                moved++;
            }
        }

        moved.ShouldBe(108);
    }

    [Fact]
    public void Propose_WithASingleShard_ReturnsIt()
    {
        PlacementSeed.Propose(Partition("east"), TestShards.Create(TestShards.West())).ShouldBe(ShardAlias.Parse("p9xm"));
    }

    [Fact]
    public void TiedScores_GoToTheOrdinallySmallestAlias_InAnyOrder()
    {
        // SHA-256 ties are unreachable through Propose, so the tie-break is exercised on the selection step directly.
        ShardAlias[] aliases = [ShardAlias.Parse("p9xm"), ShardAlias.Parse("k7q2"), ShardAlias.Parse("r3vd")];

        PlacementSeed.SelectHighest(aliases, _ => new byte[32]).ShouldBe(ShardAlias.Parse("k7q2"));
        PlacementSeed.SelectHighest(aliases.Reverse(), _ => new byte[32]).ShouldBe(ShardAlias.Parse("k7q2"));
    }

    [Fact]
    public void Scores_CompareAsUnsignedBytes()
    {
        // 0x80 must outrank 0x7f: a signed comparison would invert the order.
        ShardAlias low = ShardAlias.Parse("aaaa");
        ShardAlias high = ShardAlias.Parse("zzzz");

        PlacementSeed.SelectHighest([high, low], alias => alias == low ? [0x80] : [0x7f]).ShouldBe(low);
    }

    [Fact]
    public void Propose_RejectsNullArguments()
    {
        Should.Throw<ArgumentNullException>(() => PlacementSeed.Propose(null!, ThreeShards()));
        Should.Throw<ArgumentNullException>(() => PlacementSeed.Propose(Partition("east"), null!));
    }

    internal static ShardRegistry ThreeShards() => TestShards.Create(TestShards.East(), TestShards.West(), North());

    private static Core.Configuration.ShardOptions North() => TestShards.Shard("north", "r3vd", "https://north.example/fhir");

    private static PlacementKey Partition(string scope) => PlacementKey.CreatePartition(PlacementScope.Parse(scope));

    private static IEnumerable<PlacementKey> ManyKeys() =>
        Enumerable.Range(0, 300).Select(i => Partition("t" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
}
