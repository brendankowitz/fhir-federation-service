using System.Globalization;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class LineageRegisterRecordTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly ShardAlias West = ShardAlias.Parse("west");
    private static readonly Guid Token = Guid.NewGuid();
    private static readonly Guid RecoveryId = Guid.NewGuid();
    private static readonly BackendLineage From = new(East, Token, 1);

    public static TheoryData<LineageRecoveryStep> StepsBeforeReopening() =>
        [.. Enum.GetValues<LineageRecoveryStep>().Where(step => step != LineageRecoveryStep.Reopened)];

    [Fact]
    public void Position_RefusesASequenceBelowOneOrAMalformedHash()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new RegisterPosition(0, Hash(1)));
        Should.Throw<ArgumentOutOfRangeException>(() => new RegisterPosition(-1, Hash(1)));
        Should.Throw<ArgumentNullException>(() => new RegisterPosition(1, null!));
        Should.Throw<ArgumentException>(() => new RegisterPosition(1, Hash(1).ToUpperInvariant().Replace('0', 'A')));
        Should.Throw<ArgumentException>(() => new RegisterPosition(1, "abc"));
    }

    [Fact]
    public void Position_StopsAtMaxSequence()
    {
        new RegisterPosition(RegisterPosition.MaxSequence, Hash(1)).Sequence.ShouldBe(1_000_000);
        Should.Throw<ArgumentOutOfRangeException>(() => new RegisterPosition(RegisterPosition.MaxSequence + 1, Hash(1)));
    }

    [Fact]
    public void Position_IsEqualOnlyWithTheSameSequenceAndHash()
    {
        new RegisterPosition(2, Hash(1)).ShouldBe(new RegisterPosition(2, Hash(1)));
        new RegisterPosition(2, Hash(1)).ShouldNotBe(new RegisterPosition(3, Hash(1)));
        new RegisterPosition(2, Hash(1)).ShouldNotBe(new RegisterPosition(2, Hash(2)));
    }

    [Theory]
    [InlineData(1, LineageRecoveryStep.Closed, 2)]
    [InlineData(1, LineageRecoveryStep.Excluded, 3)]
    [InlineData(1, LineageRecoveryStep.GenerationAdvanced, 5)]
    [InlineData(1, LineageRecoveryStep.WitnessVerified, 7)]
    [InlineData(1, LineageRecoveryStep.Sealed, 8)]
    [InlineData(1, LineageRecoveryStep.Reopened, 9)]
    [InlineData(2, LineageRecoveryStep.Closed, 6)]
    [InlineData(2, LineageRecoveryStep.Excluded, 7)]
    [InlineData(2, LineageRecoveryStep.GenerationAdvanced, 9)]
    [InlineData(2, LineageRecoveryStep.WitnessVerified, 11)]
    [InlineData(2, LineageRecoveryStep.Sealed, 12)]
    [InlineData(2, LineageRecoveryStep.Reopened, 13)]
    [InlineData(3, LineageRecoveryStep.Closed, 10)]
    [InlineData(3, LineageRecoveryStep.Excluded, 11)]
    [InlineData(3, LineageRecoveryStep.GenerationAdvanced, 13)]
    [InlineData(3, LineageRecoveryStep.WitnessVerified, 15)]
    [InlineData(3, LineageRecoveryStep.Sealed, 16)]
    [InlineData(3, LineageRecoveryStep.Reopened, 17)]
    [InlineData(250_000, LineageRecoveryStep.Excluded, 999_999)]
    [InlineData(249_999, LineageRecoveryStep.Sealed, 1_000_000)]
    public void Receipt_RequiresRoomForAllPriorRegisterEntries(long generation, LineageRecoveryStep step, long minimumSequence)
    {
        LineageRecovery recovery = AtStep(step, new BackendLineage(East, Token, generation));

        Should.Throw<ArgumentException>(() => new RecoveryReceipt(recovery, new RegisterPosition(minimumSequence - 1, Hash(1))));
        new RecoveryReceipt(recovery, new RegisterPosition(minimumSequence, Hash(1))).Position.Sequence.ShouldBe(minimumSequence);
    }

    [Fact]
    public void Receipt_SupersedingClosureCanImmediatelyFollowTheAdvance()
    {
        RecoveryReceipt advance = new(AtStep(LineageRecoveryStep.GenerationAdvanced), new RegisterPosition(5, Hash(5)));
        LineageRecovery closure = LineageRecovery.Close(Guid.NewGuid(), advance.Recovery.To!, Hash(6));

        Should.Throw<ArgumentException>(() => new RecoveryReceipt(closure, advance.Position));
        new RecoveryReceipt(closure, new RegisterPosition(6, Hash(6))).Recovery.From.Generation.ShouldBe(2);
    }

    [Theory]
    [InlineData(250_001)]
    [InlineData(536_870_913)]
    [InlineData(long.MaxValue)]
    public void Receipt_RefusesAnUnreachableGenerationWithoutOverflow(long generation)
    {
        LineageRecovery closure = LineageRecovery.Close(RecoveryId, new BackendLineage(East, Token, generation), Hash(1));

        RegisterPosition position = new(RegisterPosition.MaxSequence, Hash(1));

        Should.Throw<ArgumentException>(() => new RecoveryReceipt(closure, position));
    }

    [Fact]
    public void Receipt_RefusesNulls()
    {
        Should.Throw<ArgumentNullException>(() => new RecoveryReceipt(null!, new RegisterPosition(2, Hash(1))));
        Should.Throw<ArgumentNullException>(() => new RecoveryReceipt(AtStep(LineageRecoveryStep.Closed), null!));
    }

    [Fact]
    public void Receipt_IsEqualOnlyForTheSameRecoveryAndPosition()
    {
        RecoveryReceipt receipt = new(AtStep(LineageRecoveryStep.Excluded), new RegisterPosition(3, Hash(1)));

        new RecoveryReceipt(AtStep(LineageRecoveryStep.Excluded), new RegisterPosition(3, Hash(1))).ShouldBe(receipt);
        new RecoveryReceipt(AtStep(LineageRecoveryStep.Excluded), new RegisterPosition(4, Hash(1))).ShouldNotBe(receipt);
        new RecoveryReceipt(AtStep(LineageRecoveryStep.Excluded), new RegisterPosition(3, Hash(2))).ShouldNotBe(receipt);
        new RecoveryReceipt(AtStep(LineageRecoveryStep.Closed), new RegisterPosition(3, Hash(1))).ShouldNotBe(receipt);
    }

    [Fact]
    public void Receipt_ReplayedAfterSupersessionStaysEqualWhileTheReadStandingDiffers()
    {
        // The receipt CloseAsync or RecordAsync returned, and an identical replay's receipt after a later supersession.
        RecoveryReceipt original = new(AtStep(LineageRecoveryStep.Excluded), new RegisterPosition(3, Hash(1)));
        RecoveryReceipt replayed = new(AtStep(LineageRecoveryStep.Excluded), new RegisterPosition(3, Hash(1)));
        RecordedRecovery before = new(original, null, true);
        RecordedRecovery after = new(replayed, Guid.NewGuid(), false);

        replayed.ShouldBe(original);
        replayed.GetHashCode().ShouldBe(original.GetHashCode());
        after.Receipt.ShouldBe(before.Receipt);
        after.ShouldNotBe(before);
    }

    [Fact]
    public void Recorded_RefusesAnEmptyOrSelfSupersession()
    {
        RecoveryReceipt receipt = new(AtStep(LineageRecoveryStep.Excluded), new RegisterPosition(3, Hash(1)));

        Should.Throw<ArgumentException>(() => new RecordedRecovery(receipt, Guid.Empty, false));
        Should.Throw<ArgumentException>(() => new RecordedRecovery(receipt, RecoveryId, false));
        Should.Throw<ArgumentNullException>(() => new RecordedRecovery(null!, null, true));
    }

    [Fact]
    public void Recorded_RefusesASupersededRecoveryThatIsLatestOrReopened()
    {
        Guid successor = Guid.NewGuid();
        RecoveryReceipt sealedReceipt = new(AtStep(LineageRecoveryStep.Sealed), new RegisterPosition(8, Hash(1)));

        Should.Throw<ArgumentException>(() => new RecordedRecovery(sealedReceipt, successor, true));
        Should.Throw<ArgumentException>(() => new RecordedRecovery(
            new RecoveryReceipt(AtStep(LineageRecoveryStep.Reopened), new RegisterPosition(9, Hash(1))), successor, false));

        RecordedRecovery superseded = new(sealedReceipt, successor, false);
        superseded.Receipt.ShouldBe(sealedReceipt);
        superseded.SupersededBy.ShouldBe(successor);
        superseded.IsLatest.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(StepsBeforeReopening))]
    public void Recorded_RefusesAnEarlierRecoveryNeitherReopenedNorSuperseded(LineageRecoveryStep step)
    {
        RecoveryReceipt receipt = new(AtStep(step), new RegisterPosition(9, Hash(1)));

        Should.Throw<ArgumentException>(() => new RecordedRecovery(receipt, null, false));
    }

    [Fact]
    public void Recorded_AcceptsAnEarlierReopenedRecovery()
    {
        RecoveryReceipt receipt = new(AtStep(LineageRecoveryStep.Reopened), new RegisterPosition(9, Hash(1)));

        RecordedRecovery earlier = new(receipt, null, false);

        earlier.Receipt.ShouldBe(receipt);
        earlier.SupersededBy.ShouldBeNull();
        earlier.IsLatest.ShouldBeFalse();
    }

    [Fact]
    public void Recovery_EqualityIsTheReplayIdentity()
    {
        LineageRecovery recovery = AtStep(LineageRecoveryStep.Excluded);
        LineageRecovery same = LineageRecovery.Close(RecoveryId, From, Hash(1)).Exclude(Hash(2));

        same.ShouldBe(recovery);
        same.GetHashCode().ShouldBe(recovery.GetHashCode());
        recovery.Equals((object)same).ShouldBeTrue();
        recovery.Equals(null).ShouldBeFalse();

        LineageRecovery.Close(RecoveryId, From, Hash(1)).Exclude(Hash(3)).ShouldNotBe(recovery);
        LineageRecovery.Close(RecoveryId, From, Hash(9)).Exclude(Hash(2)).ShouldNotBe(recovery);
        LineageRecovery.Close(Guid.NewGuid(), From, Hash(1)).Exclude(Hash(2)).ShouldNotBe(recovery);
        LineageRecovery.Close(RecoveryId, new BackendLineage(East, Token, 5), Hash(1)).Exclude(Hash(2)).ShouldNotBe(recovery);
        AtStep(LineageRecoveryStep.Closed).ShouldNotBe(recovery);
    }

    [Fact]
    public void ClosureAuthority_RefusesEmptyIdsAndAMalformedGrantHash()
    {
        Guid authorityId = Guid.NewGuid();

        Should.Throw<ArgumentNullException>(() => new LineageClosureAuthority(null!, RecoveryId, authorityId, Hash(1)));
        Should.Throw<ArgumentException>(() => new LineageClosureAuthority(East, Guid.Empty, authorityId, Hash(1)));
        Should.Throw<ArgumentException>(() => new LineageClosureAuthority(East, RecoveryId, Guid.Empty, Hash(1)));
        Should.Throw<ArgumentNullException>(() => new LineageClosureAuthority(East, RecoveryId, authorityId, null!));
        Should.Throw<ArgumentException>(() => new LineageClosureAuthority(East, RecoveryId, authorityId, "not-a-hash"));
    }

    [Fact]
    public void ClosureAuthority_NamesOnlyTheClosureOfItsShardAndRecovery()
    {
        LineageClosureAuthority authority = new(East, RecoveryId, Guid.NewGuid(), Hash(1));

        authority.Names(AtStep(LineageRecoveryStep.Closed)).ShouldBeTrue();
        authority.Names(AtStep(LineageRecoveryStep.Excluded)).ShouldBeFalse();
        authority.Names(LineageRecovery.Close(Guid.NewGuid(), From, Hash(1))).ShouldBeFalse();
        authority.Names(LineageRecovery.Close(RecoveryId, new BackendLineage(West, Token, From.Generation), Hash(1))).ShouldBeFalse();
        Should.Throw<ArgumentNullException>(() => authority.Names(null!));
    }

    [Fact]
    public void ClosureAuthority_MayUseTheRecoveryIdAsItsOwnId()
    {
        new LineageClosureAuthority(East, RecoveryId, RecoveryId, Hash(1)).AuthorityId.ShouldBe(RecoveryId);
    }

    [Fact]
    public void ClosureAuthority_OneAuthorityIdMayCloseTheSameRecoveryOnEachShardItCovers()
    {
        // Single use is keyed by shard and authority id, so each shard gets its own value with the same id.
        Guid authorityId = Guid.NewGuid();
        LineageClosureAuthority east = new(East, RecoveryId, authorityId, Hash(1));
        LineageClosureAuthority west = new(West, RecoveryId, authorityId, Hash(1));
        LineageRecovery westClosure = LineageRecovery.Close(RecoveryId, new BackendLineage(West, Guid.NewGuid(), 2), Hash(1));

        east.Names(AtStep(LineageRecoveryStep.Closed)).ShouldBeTrue();
        west.Names(westClosure).ShouldBeTrue();
        east.Names(westClosure).ShouldBeFalse();
        west.Names(AtStep(LineageRecoveryStep.Closed)).ShouldBeFalse();
        east.ShouldNotBe(west);
    }

    [Fact]
    public void Establishment_IsGenerationOneOfANewLineage()
    {
        ShardId shardId = ShardId.Parse("east-1");

        ShardEstablishment establishment = new(East, shardId, Token, Hash(1));

        establishment.Lineage.ShouldBe(new BackendLineage(East, Token, 1));
        establishment.ShardId.ShouldBe(shardId);
        establishment.EstablishmentEvidenceHash.ShouldBe(Hash(1));
    }

    [Fact]
    public void Establishment_RefusesMissingOrMalformedParts()
    {
        ShardId shardId = ShardId.Parse("east-1");

        Should.Throw<ArgumentNullException>(() => new ShardEstablishment(null!, shardId, Token, Hash(1)));
        Should.Throw<ArgumentNullException>(() => new ShardEstablishment(East, null!, Token, Hash(1)));
        Should.Throw<ArgumentException>(() => new ShardEstablishment(East, shardId, Guid.Empty, Hash(1)));
        Should.Throw<ArgumentException>(() => new ShardEstablishment(East, shardId, Token, "not-a-hash"));
    }

    [Fact]
    public void Genesis_RefusesAnEmptyIdOrBlankIdentities()
    {
        Guid id = Guid.NewGuid();

        Should.Throw<ArgumentException>(() => new FederationGenesis(Guid.Empty, "fed", "register", "evidence"));
        Should.Throw<ArgumentException>(() => new FederationGenesis(id, " ", "register", "evidence"));
        Should.Throw<ArgumentException>(() => new FederationGenesis(id, "fed", "", "evidence"));
        Should.Throw<ArgumentNullException>(() => new FederationGenesis(id, "fed", "register", null!));
    }

    [Fact]
    public void Genesis_IsEqualOnlyToTheSameAnchor()
    {
        Guid id = Guid.NewGuid();
        FederationGenesis genesis = new(id, "fed", "register", "evidence");

        new FederationGenesis(id, "fed", "register", "evidence").ShouldBe(genesis);
        new FederationGenesis(Guid.NewGuid(), "fed", "register", "evidence").ShouldNotBe(genesis);
        new FederationGenesis(id, "fed", "register", "other-evidence").ShouldNotBe(genesis);
    }

    private static LineageRecovery AtStep(LineageRecoveryStep step, BackendLineage? from = null) =>
        LineageRecovery.Restore(RecoveryId, from ?? From, step, [.. Enumerable.Range(1, (int)step).Select(Hash)]);

    private static string Hash(int n) => n.ToString("x64", CultureInfo.InvariantCulture);
}
