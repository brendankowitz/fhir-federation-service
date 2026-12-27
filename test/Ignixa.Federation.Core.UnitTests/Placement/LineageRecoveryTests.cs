using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class LineageRecoveryTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly ResourceType Marker = ResourceType.Parse("Basic");
    private static readonly Guid Token = Guid.NewGuid();
    private static readonly Guid RecoveryId = Guid.NewGuid();
    private static readonly BackendLineage From = new(East, Token, 4);
    private static readonly BackendLineage Advanced = new(East, Token, 5);

    // The step methods, each with the only step it may be called from.
    private static readonly IReadOnlyDictionary<string, (LineageRecoveryStep Predecessor, Func<LineageRecovery, LineageRecovery> Run)> Steps =
        new Dictionary<string, (LineageRecoveryStep, Func<LineageRecovery, LineageRecovery>)>
        {
            [nameof(LineageRecovery.Exclude)] = (LineageRecoveryStep.Closed, recovery => recovery.Exclude(Hash(2))),
            [nameof(LineageRecovery.AdvanceGeneration)] = (LineageRecoveryStep.Excluded, recovery => recovery.AdvanceGeneration(Hash(3))),
            [nameof(LineageRecovery.VerifyWitness)] = (LineageRecoveryStep.GenerationAdvanced, recovery => recovery.VerifyWitness(Witness(Advanced), Hash(4))),
            [nameof(LineageRecovery.Seal)] = (LineageRecoveryStep.WitnessVerified, recovery => recovery.Seal(Hash(5))),
            [nameof(LineageRecovery.Reopen)] = (LineageRecoveryStep.Sealed, recovery => recovery.Reopen(Hash(6))),
        };

    public static TheoryData<LineageRecoveryStep, string> EveryStepAndMethod()
    {
        var data = new TheoryData<LineageRecoveryStep, string>();
        foreach (LineageRecoveryStep step in Enum.GetValues<LineageRecoveryStep>())
        {
            foreach (string method in Steps.Keys)
            {
                data.Add(step, method);
            }
        }

        return data;
    }

    public static TheoryData<LineageRecoveryStep> EveryStep() => [.. Enum.GetValues<LineageRecoveryStep>()];

    [Fact]
    public void Recovery_AdvancesInTheOnlyLegalOrder()
    {
        LineageRecovery closed = LineageRecovery.Close(RecoveryId, From, Hash(1));
        LineageRecovery excluded = closed.Exclude(Hash(2));
        LineageRecovery advanced = excluded.AdvanceGeneration(Hash(3));
        LineageRecovery verified = advanced.VerifyWitness(Witness(Advanced), Hash(4));
        LineageRecovery sealedRecovery = verified.Seal(Hash(5));
        LineageRecovery reopened = sealedRecovery.Reopen(Hash(6));

        LineageRecovery[] path = [closed, excluded, advanced, verified, sealedRecovery, reopened];
        path.Select(recovery => recovery.Step).ShouldBe(Enum.GetValues<LineageRecoveryStep>());
        path.ShouldAllBe(recovery => recovery.RecoveryId == RecoveryId && recovery.From == From);
        path.Select(recovery => recovery.StepEvidence.Count).ShouldBe([1, 2, 3, 4, 5, 6]);
        reopened.StepEvidence.ShouldBe([Hash(1), Hash(2), Hash(3), Hash(4), Hash(5), Hash(6)]);
        path.Select(recovery => recovery.AuthorizesReopening).ShouldBe([false, false, false, false, false, true]);
        closed.To.ShouldBeNull();
        excluded.To.ShouldBeNull();
        path.Skip(2).ShouldAllBe(recovery => recovery.To == Advanced);
    }

    [Fact]
    public void Steps_LeaveTheEarlierRecoveryUnchanged()
    {
        LineageRecovery closed = LineageRecovery.Close(RecoveryId, From, Hash(1));

        closed.Exclude(Hash(2));

        closed.Step.ShouldBe(LineageRecoveryStep.Closed);
        closed.StepEvidence.ShouldBe([Hash(1)]);
    }

    [Theory]
    [MemberData(nameof(EveryStepAndMethod))]
    public void EachStep_IsLegalOnlyFromItsImmediatePredecessor(LineageRecoveryStep current, string method)
    {
        LineageRecovery recovery = LineageRecovery.Restore(RecoveryId, From, current, Evidence(current));
        (LineageRecoveryStep predecessor, Func<LineageRecovery, LineageRecovery> run) = Steps[method];

        if (current == predecessor)
        {
            run(recovery).Step.ShouldBe(current + 1);
        }
        else
        {
            Should.Throw<InvalidOperationException>(() => run(recovery));
        }
    }

    [Fact]
    public void AdvanceGeneration_IsExactlyOneMoreOnTheSameShardAndToken()
    {
        LineageRecovery advanced = LineageRecovery.Close(RecoveryId, From, Hash(1)).Exclude(Hash(2)).AdvanceGeneration(Hash(3));

        advanced.To.ShouldBe(new BackendLineage(From.Shard, From.LineageToken, From.Generation + 1));
        From.IsSupersededBy(advanced.To!).ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(EveryStep))]
    public void Restore_AuthorizesReopeningOnlyAtReopened(LineageRecoveryStep step)
    {
        LineageRecovery restored = LineageRecovery.Restore(RecoveryId, From, step, Evidence(step));

        restored.Step.ShouldBe(step);
        restored.StepEvidence.ShouldBe(Evidence(step));
        restored.AuthorizesReopening.ShouldBe(step == LineageRecoveryStep.Reopened);
        restored.To.ShouldBe(step >= LineageRecoveryStep.GenerationAdvanced ? Advanced : null);
    }

    [Fact]
    public void Restore_RefusesInconsistentState()
    {
        string[] three = Evidence(LineageRecoveryStep.GenerationAdvanced);

        Should.Throw<ArgumentException>(() => LineageRecovery.Restore(RecoveryId, From, LineageRecoveryStep.Excluded, three));
        Should.Throw<ArgumentException>(() => LineageRecovery.Restore(RecoveryId, From, LineageRecoveryStep.WitnessVerified, three));
        Should.Throw<ArgumentException>(() => LineageRecovery.Restore(RecoveryId, From, LineageRecoveryStep.Closed, []));
        Should.Throw<ArgumentOutOfRangeException>(() => LineageRecovery.Restore(RecoveryId, From, 0, []));
        Should.Throw<ArgumentOutOfRangeException>(() => LineageRecovery.Restore(RecoveryId, From, (LineageRecoveryStep)7, Evidence(LineageRecoveryStep.Reopened)));
        Should.Throw<ArgumentException>(() => LineageRecovery.Restore(RecoveryId, From, LineageRecoveryStep.Closed, ["not-a-hash"]));
        Should.Throw<ArgumentException>(() => LineageRecovery.Restore(Guid.Empty, From, LineageRecoveryStep.Closed, [Hash(1)]));
        Should.Throw<ArgumentNullException>(() => LineageRecovery.Restore(RecoveryId, null!, LineageRecoveryStep.Closed, [Hash(1)]));
        Should.Throw<ArgumentNullException>(() => LineageRecovery.Restore(RecoveryId, From, LineageRecoveryStep.Closed, null!));
    }

    [Fact]
    public void Steps_RefuseAMissingRecoveryIdLineageOrMalformedEvidence()
    {
        Should.Throw<ArgumentException>(() => LineageRecovery.Close(Guid.Empty, From, Hash(1)));
        Should.Throw<ArgumentNullException>(() => LineageRecovery.Close(RecoveryId, null!, Hash(1)));
        Should.Throw<ArgumentException>(() => LineageRecovery.Close(RecoveryId, From, Hash(1).ToUpperInvariant()));
        Should.Throw<ArgumentNullException>(() => LineageRecovery.Close(RecoveryId, From, null!));
        Should.Throw<ArgumentException>(() => LineageRecovery.Close(RecoveryId, From, Hash(1)).Exclude(Hash(2)[1..]));
    }

    [Fact]
    public void Witness_ConfirmsOnlyTheExactExpectedLineage()
    {
        LineageWitness witness = Witness(Advanced);

        witness.Confirms(Advanced).ShouldBeTrue();
        witness.Confirms(From).ShouldBeFalse();
        witness.Confirms(new BackendLineage(East, Token, 6)).ShouldBeFalse();
        witness.Confirms(new BackendLineage(East, Guid.NewGuid(), 5)).ShouldBeFalse();
        Should.Throw<ArgumentNullException>(() => witness.Confirms(null!));
    }

    [Fact]
    public void VerifyWitness_RefusesAWitnessThatDoesNotConfirmTheAdvancedLineage()
    {
        LineageRecovery advanced = LineageRecovery.Restore(RecoveryId, From, LineageRecoveryStep.GenerationAdvanced, Evidence(LineageRecoveryStep.GenerationAdvanced));

        Should.Throw<InvalidOperationException>(() => advanced.VerifyWitness(Witness(From), Hash(4)));
        Should.Throw<InvalidOperationException>(() => advanced.VerifyWitness(Witness(new BackendLineage(East, Token, 6)), Hash(4)));
        Should.Throw<InvalidOperationException>(() => advanced.VerifyWitness(Witness(new BackendLineage(East, Guid.NewGuid(), 5)), Hash(4)));
        Should.Throw<InvalidOperationException>(() => advanced.VerifyWitness(Witness(new BackendLineage(ShardAlias.Parse("west"), Token, 5)), Hash(4)));
        Should.Throw<ArgumentNullException>(() => advanced.VerifyWitness(null!, Hash(4)));
    }

    [Fact]
    public void Witness_RefusesAMarkerOnAnotherShardOrOutsideTheMarkerNamespace()
    {
        ControlMarkerId marker = ControlMarkerId.New();

        Should.Throw<ArgumentException>(() => new LineageWitness(marker.For(ShardAlias.Parse("west"), Marker), Advanced));
        Should.Throw<ArgumentException>(() => new LineageWitness(SentinelId.New().For(new QualifiedIdentity(East, Marker, ResourceId.Parse("b1"))), Advanced));
        Should.Throw<ArgumentException>(() => new LineageWitness(new QualifiedIdentity(East, Marker, ResourceId.Parse("b1")), Advanced));
        Should.Throw<ArgumentException>(() => new LineageWitness(
            new QualifiedIdentity(East, Marker, ResourceId.Parse(marker.Value.Value.ToUpperInvariant())), Advanced));
        Should.Throw<ArgumentException>(() => new LineageWitness(new QualifiedIdentity(East, Marker, ResourceId.Parse("ixfed-m-1")), Advanced));
        Should.Throw<ArgumentNullException>(() => new LineageWitness(null!, Advanced));
        Should.Throw<ArgumentNullException>(() => new LineageWitness(marker.For(East, Marker), null!));
    }

    private static LineageWitness Witness(BackendLineage observed) => new(ControlMarkerId.New().For(observed.Shard, Marker), observed);

    private static string Hash(int step) => new("abcdef"[step - 1], 64);

    private static string[] Evidence(LineageRecoveryStep step) =>
        [.. Enumerable.Range(1, Math.Clamp((int)step, 0, 6)).Select(Hash)];
}
