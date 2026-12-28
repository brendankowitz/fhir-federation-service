using System.Globalization;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class LineageHistoryTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly ShardAlias West = ShardAlias.Parse("west");
    private static readonly Guid Token = Guid.NewGuid();

    public static TheoryData<string, LineageReading[]> MalformedHistories() => new()
    {
        { "empty", [] },
        { "starts after establishment", [Reading(2, 1)] },
        { "sequence gap", [Reading(1, 1), Reading(3, 1)] },
        { "sequence repeats", [Reading(1, 1), Reading(1, 1)] },
        { "established above generation 1", [Reading(1, 2)] },
        { "generation skips", [Reading(1, 1), Reading(2, 3)] },
        { "generation decreases", [Reading(1, 1), Reading(2, 2), Reading(3, 1)] },
        { "another shard", [Reading(1, 1), new LineageReading(new BackendLineage(West, Token, 1), Position(2))] },
        { "another token", [Reading(1, 1), new LineageReading(new BackendLineage(East, Guid.NewGuid(), 1), Position(2))] },
    };

    [Fact]
    public void History_ExposesItsShardEntriesAndHead()
    {
        LineageReading[] entries = [Reading(1, 1), Reading(2, 1), Reading(3, 2), Reading(4, 2)];

        LineageHistory history = new(entries);

        history.Shard.ShouldBe(East);
        history.Entries.ShouldBe(entries);
        history.Head.ShouldBe(Reading(4, 2));
    }

    [Fact]
    public void History_KeepsItsOwnCopyOfTheEntries()
    {
        LineageReading[] entries = [Reading(1, 1), Reading(2, 2)];
        LineageHistory history = new(entries);

        entries[1] = Reading(2, 1);

        history.Head.ShouldBe(Reading(2, 2));
    }

    [Theory]
    [MemberData(nameof(MalformedHistories))]
    public void History_RefusesAnythingButOneShardsEstablishedContiguousLog(string reason, LineageReading[] entries)
    {
        Should.Throw<ArgumentException>(() => new LineageHistory(entries), reason);
    }

    [Fact]
    public void History_RefusesNullEntries()
    {
        Should.Throw<ArgumentNullException>(() => new LineageHistory(null!));
        Should.Throw<ArgumentNullException>(() => new LineageHistory([null!]));
        Should.Throw<ArgumentNullException>(() => new LineageHistory([Reading(1, 1), null!]));
    }

    [Fact]
    public void Contains_IsTrueOnlyForAnExactEntry()
    {
        LineageHistory history = new([Reading(1, 1), Reading(2, 1), Reading(3, 2)]);

        history.Contains(Reading(1, 1)).ShouldBeTrue();
        history.Contains(Reading(3, 2)).ShouldBeTrue();
        history.Contains(Reading(4, 2)).ShouldBeFalse();
        history.Contains(Reading(2, 2)).ShouldBeFalse();
        history.Contains(new LineageReading(new BackendLineage(East, Token, 1), new RegisterPosition(2, Hash(99)))).ShouldBeFalse();
        history.Contains(new LineageReading(new BackendLineage(East, Guid.NewGuid(), 1), Position(2))).ShouldBeFalse();
    }

    [Fact]
    public void Contains_RefusesAReadingOfAnotherShard()
    {
        LineageHistory history = new([Reading(1, 1)]);

        Should.Throw<ArgumentException>(() => history.Contains(new LineageReading(new BackendLineage(West, Token, 1), Position(1))));
        Should.Throw<ArgumentNullException>(() => history.Contains(null!));
    }

    [Fact]
    public void Reading_RefusesNulls()
    {
        Should.Throw<ArgumentNullException>(() => new LineageReading(null!, Position(1)));
        Should.Throw<ArgumentNullException>(() => new LineageReading(new BackendLineage(East, Token, 1), null!));
    }

    private static LineageReading Reading(long sequence, long generation) =>
        new(new BackendLineage(East, Token, generation), Position(sequence));

    private static RegisterPosition Position(long sequence) => new(sequence, Hash((int)sequence));

    private static string Hash(int n) => n.ToString("x64", CultureInfo.InvariantCulture);
}
