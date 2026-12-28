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
    private static readonly Guid RecoveryId = Guid.NewGuid();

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
        Should.Throw<ArgumentNullException>(() => history.Contains((LineageReading)null!));
    }

    [Theory]
    [InlineData(ReceiptKind.Binding, 4)]
    [InlineData(ReceiptKind.Marker, 6)]
    [InlineData(ReceiptKind.RecoveryStep, 3)]
    public void Contains_FindsAReceiptPositionTheHistoryHolds(ReceiptKind kind, long sequence)
    {
        Recovered().Contains(PositionOf(kind, Position(sequence))).ShouldBeTrue();
    }

    [Theory]
    [InlineData(ReceiptKind.Binding)]
    [InlineData(ReceiptKind.Marker)]
    [InlineData(ReceiptKind.RecoveryStep)]
    public void Contains_DoesNotFindAReceiptPositionBeyondTheHead(ReceiptKind kind)
    {
        // A sealed receipt that outlived a truncated tail: the history is a valid chain, but the witness is not on it.
        Recovered().Contains(PositionOf(kind, Position(7))).ShouldBeFalse();
    }

    [Theory]
    [InlineData(ReceiptKind.Binding, 4)]
    [InlineData(ReceiptKind.Marker, 6)]
    [InlineData(ReceiptKind.RecoveryStep, 3)]
    public void Contains_DoesNotFindAReceiptPositionAtAHeldSequenceWithAnotherHash(ReceiptKind kind, long sequence)
    {
        Recovered().Contains(PositionOf(kind, new RegisterPosition(sequence, Hash(99)))).ShouldBeFalse();
    }

    [Fact]
    public void Contains_RefusesANullPosition()
    {
        Should.Throw<ArgumentNullException>(() => Recovered().Contains((RegisterPosition)null!));
    }

    [Fact]
    public void Reading_RefusesNulls()
    {
        Should.Throw<ArgumentNullException>(() => new LineageReading(null!, Position(1)));
        Should.Throw<ArgumentNullException>(() => new LineageReading(new BackendLineage(East, Token, 1), null!));
    }

    public enum ReceiptKind
    {
        Binding,
        Marker,
        RecoveryStep,
    }

    private static LineageReading Reading(long sequence, long generation) =>
        new(new BackendLineage(East, Token, generation), Position(sequence));

    // Establishment, Closed, Excluded, the binding, GenerationAdvanced, then the marker for the advanced lineage.
    private static LineageHistory Recovered() =>
        new([Reading(1, 1), Reading(2, 1), Reading(3, 1), Reading(4, 1), Reading(5, 2), Reading(6, 2)]);

    // The position a caller takes from each kind of receipt; a marker registration's receipt is the position itself.
    private static RegisterPosition PositionOf(ReceiptKind kind, RegisterPosition position) => kind switch
    {
        ReceiptKind.Binding => new RestoreBinding(
            East, RecoveryId, new RestoreOperation(Guid.NewGuid(), RestoreOperationKind.RestoreToNew, Hash(50)), position).Position,
        ReceiptKind.Marker => position,
        ReceiptKind.RecoveryStep => new RecoveryReceipt(
            LineageRecovery.Restore(RecoveryId, new BackendLineage(East, Token, 1), LineageRecoveryStep.Excluded, [Hash(51), Hash(52)]),
            position).Position,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static RegisterPosition Position(long sequence) => new(sequence, Hash((int)sequence));

    private static string Hash(int n) => n.ToString("x64", CultureInfo.InvariantCulture);
}
