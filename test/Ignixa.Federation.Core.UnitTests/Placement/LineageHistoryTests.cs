using System.Globalization;
using Ignixa.Federation.Core.Identity;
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
        { "generation skips", [.. Enumerable.Range(1, 8).Select(i => Reading(i, 1)), Reading(9, 3)] },
        { "generation decreases", [.. Recovered().Entries, Reading(7, 1)] },
        { "another shard", [Reading(1, 1), new LineageReading(new BackendLineage(West, Token, 1), Position(2))] },
        { "another token", [Reading(1, 1), new LineageReading(new BackendLineage(East, Guid.NewGuid(), 1), Position(2))] },
    };

    [Fact]
    public void History_ExposesItsShardEntriesAndHead()
    {
        LineageReading[] entries = [Reading(1, 1), Reading(2, 1), Reading(3, 1), Reading(4, 1), Reading(5, 2)];

        LineageHistory history = new(entries);

        history.Shard.ShouldBe(East);
        history.Entries.ShouldBe(entries);
        history.Head.ShouldBe(Reading(5, 2));
    }

    [Fact]
    public void History_KeepsItsOwnCopyOfTheEntries()
    {
        LineageReading[] entries = [Reading(1, 1), Reading(2, 1)];
        LineageHistory history = new(entries);

        entries[1] = Reading(1, 1);

        history.Head.ShouldBe(Reading(2, 1));
    }

    [Fact]
    public void History_RequiresFourEntriesBetweenAdvancesEvenAfterADelayedAdvance()
    {
        // An initial marker delays the first advance to 6. Sequence 9 meets the absolute floor, but not the gap.
        LineageReading[] prefix = [
            Reading(1, 1), Reading(2, 1), Reading(3, 1), Reading(4, 1), Reading(5, 1),
            Reading(6, 2), Reading(7, 2), Reading(8, 2),
        ];

        Should.Throw<ArgumentException>(() => new LineageHistory([.. prefix, Reading(9, 3)]));
        new LineageHistory([.. prefix, Reading(9, 2), Reading(10, 3)]).Head.ShouldBe(Reading(10, 3));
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
        LineageHistory history = Recovered();

        history.Contains(Reading(1, 1)).ShouldBeTrue();
        history.Contains(Reading(6, 2)).ShouldBeTrue();
        history.Contains(Reading(7, 2)).ShouldBeFalse();
        history.Contains(Reading(5, 1)).ShouldBeFalse();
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
    public void MarkerRegistration_RefusesNullsAndAnotherShardsLog()
    {
        RegisteredMarker marker = Marker(2);
        RegisterPosition position = Position(6);

        Should.Throw<ArgumentNullException>(() => new MarkerRegistration(null!, marker, position));
        Should.Throw<ArgumentNullException>(() => new MarkerRegistration(East, null!, position));
        Should.Throw<ArgumentNullException>(() => new MarkerRegistration(East, marker, null!));
        Should.Throw<ArgumentException>(() => new MarkerRegistration(West, marker, position));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 6)]
    public void MarkerRegistration_FollowsEstablishmentOrAdvance(long generation, long minimumSequence)
    {
        RegisteredMarker marker = Marker(generation);

        Should.Throw<ArgumentException>(() => new MarkerRegistration(East, marker, Position(minimumSequence - 1)));
        MarkerRegistration receipt = new(East, marker, Position(minimumSequence));
        receipt.Shard.ShouldBe(East);
        receipt.Marker.ShouldBe(marker);
        receipt.Position.ShouldBe(Position(minimumSequence));
    }

    [Fact]
    public void MarkerRegistration_ReplayIsEqualOnlyForTheSameMarkerAndPosition()
    {
        RegisteredMarker marker = Marker(2);
        MarkerRegistration receipt = new(East, marker, Position(6));
        MarkerRegistration replay = new(East, marker, Position(6));

        replay.ShouldBe(receipt);
        replay.GetHashCode().ShouldBe(receipt.GetHashCode());
        new MarkerRegistration(East, Marker(2), Position(6)).ShouldNotBe(receipt);
        new MarkerRegistration(East, marker, Position(7)).ShouldNotBe(receipt);
    }

    [Fact]
    public void Contains_RefusesANullPosition()
    {
        Should.Throw<ArgumentNullException>(() => Recovered().Contains((RegisterPosition)null!));
    }

    [Fact]
    public void Reading_RefusesEstablishmentAboveGenerationOne()
    {
        Reading(1, 1).Position.Sequence.ShouldBe(1);
        Should.Throw<ArgumentException>(() => Reading(1, 2));
    }

    [Theory]
    [InlineData(2, 5)]
    [InlineData(3, 9)]
    [InlineData(536_870_912, int.MaxValue - 2)]
    public void Reading_RequiresRoomForEveryAdvance(long generation, long minimumSequence)
    {
        Should.Throw<ArgumentException>(() => Reading(minimumSequence - 1, generation));
        Reading(minimumSequence, generation).Position.Sequence.ShouldBe(minimumSequence);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(long.MaxValue)]
    public void Reading_RefusesAnUnreachableGenerationWithoutOverflow(long generation)
    {
        Should.Throw<ArgumentException>(() => Reading(int.MaxValue, generation));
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

    private static RegisteredMarker Marker(long generation) =>
        new(ControlMarkerId.New().For(East, ResourceType.Parse("Basic")), SentinelId.New(), Guid.NewGuid(), Hash(53),
            new BackendLineage(East, Token, generation));

    private static RegisterPosition PositionOf(ReceiptKind kind, RegisterPosition position) => kind switch
    {
        ReceiptKind.Binding => new RestoreBinding(
            East, RecoveryId, new RestoreOperation(Guid.NewGuid(), RestoreOperationKind.RestoreToNew, Hash(50)), position).Position,
        ReceiptKind.Marker => new MarkerRegistration(East, Marker(2), position).Position,
        ReceiptKind.RecoveryStep => new RecoveryReceipt(
            LineageRecovery.Restore(RecoveryId, new BackendLineage(East, Token, 1), LineageRecoveryStep.Excluded, [Hash(51), Hash(52)]),
            position).Position,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static RegisterPosition Position(long sequence) => new(sequence, Hash((int)sequence));

    private static string Hash(int n) => n.ToString("x64", CultureInfo.InvariantCulture);
}
