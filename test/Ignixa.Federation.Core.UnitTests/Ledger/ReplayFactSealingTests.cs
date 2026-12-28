using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using Ignixa.Federation.Core.Diagnostics;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// Replay-fact sealing is counted before it happens (key custody §2): blocks are reserved from the store's counter,
/// single-flight per key version, and a request takes its whole budget from memory before its unit runs. A counted
/// protector seals only within that allotment, and unused counts return only when no encryption started.
/// </summary>
public sealed class ReplayFactSealingTests
{
    // One request's budget for one encryption per body run: the first run and every restart the runner allows.
    private const int PerRequest = 1 + PlacementUnitRunner.MaxRestarts;

    private static readonly byte[] Plaintext = [1, 2, 3];
    private static readonly byte[] AssociatedData = [9];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARequest_TakesOnePlusMaxRestartsTimesItsEncryptions_FromOneReservedBlock()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 1024);

        using EncryptionAllotment first = await sealing.TakeAsync(encryptionsPerRun: 2, Ct);
        using EncryptionAllotment second = await sealing.TakeAsync(encryptionsPerRun: 1, Ct);

        first.Remaining.ShouldBe(2 * PerRequest);
        second.Remaining.ShouldBe(PerRequest);
        first.KeyVersion.ShouldBe(1);
        counter.Calls.ShouldBe(1, "both came from one block in memory");
        counter.Reserved(1).ShouldBe(1024);
    }

    [Fact]
    public async Task ConcurrentTakers_ShareOneRefill()
    {
        var counter = new FakeEncryptionCounter { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        counter.Provision(1);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 1024);

        Task<EncryptionAllotment>[] takers = [.. Enumerable.Range(0, 32).Select(_ => sealing.TakeAsync(1, Ct))];
        await Task.Delay(50, Ct);
        counter.Hold.SetResult();
        EncryptionAllotment[] allotments = await Task.WhenAll(takers);

        counter.Calls.ShouldBe(1, "one refill served every concurrent taker");
        allotments.Sum(allotment => allotment.Remaining).ShouldBe(32 * PerRequest);
        foreach (EncryptionAllotment allotment in allotments)
        {
            allotment.Dispose();
        }
    }

    [Fact]
    public async Task ARefillWhoseReplyIsLost_CountsAsUsed_AndTheNextTakerRefillsAgain()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 8);
        counter.LoseNextReply();

        await Should.ThrowAsync<PlacementUnavailableException>(() => sealing.TakeAsync(1, Ct));
        using EncryptionAllotment allotment = await sealing.TakeAsync(1, Ct);

        counter.Calls.ShouldBe(2);
        counter.Reserved(1).ShouldBe(16, "the lost block stays counted; it is never handed out");
        allotment.Remaining.ShouldBe(PerRequest);
    }

    [Theory]
    [InlineData("limit")]
    [InlineData("missing")]
    [InlineData("durability")]
    public async Task ARefusedRefill_Is503_AndCountsARefusal(string refusal)
    {
        const int Version = 7101;
        var counter = new FakeEncryptionCounter();
        if (refusal == "limit")
        {
            counter.Provision(Version, ReplayFactSealing.Limit - 4);
        }
        else if (refusal == "durability")
        {
            counter.Provision(Version);
            counter.ForceDelayedDurability();
        }

        var sealing = new ReplayFactSealing(new TestReplayFactProtector(Version), counter, blockSize: 8);
        using var refusals = new RefusalListener();

        await Should.ThrowAsync<PlacementUnavailableException>(() => sealing.TakeAsync(1, Ct));

        refusals.Of(Version, refusal).ShouldBe(1);
    }

    // #141 (JXsVc): a take that the key version's remaining capacity, as last seen, cannot cover in whole blocks is refused
    // before any refill, so no capacity is spent on a take that would fail anyway.
    [Fact]
    public async Task ATakeTheRemainingCapacityCannotCover_IsRefusedBeforeAnyRefill()
    {
        const int Version = 7142;
        var counter = new FakeEncryptionCounter();
        counter.Provision(Version, ReplayFactSealing.Limit - (2 * PerRequest) + 1);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(Version), counter, blockSize: 1);
        using var refusals = new RefusalListener();
        using (EncryptionAllotment spent = await sealing.TakeAsync(1, Ct))
        {
            // Started, so nothing returns. Seen: Limit - PerRequest + 1; PerRequest - 1 counts remain, one short of a take.
            spent.Protector.Seal(Version, Plaintext, AssociatedData);
        }

        int calls = counter.Calls;
        long reserved = counter.Reserved(Version);

        await Should.ThrowAsync<PlacementUnavailableException>(() => sealing.TakeAsync(1, Ct));

        counter.Calls.ShouldBe(calls, "refused before any refill");
        counter.Reserved(Version).ShouldBe(reserved, "no capacity was spent");
        refusals.Of(Version, "limit").ShouldBe(1);
    }

    // #141 (JXsVi): a taker whose refill failed rechecks the pool, where an allotment returned meanwhile may cover it.
    [Fact]
    public async Task ATakerWhoseRefillFails_TakesWhatWasReturnedMeanwhile()
    {
        const int Version = 7143;
        var counter = new FakeEncryptionCounter();
        counter.Provision(Version);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(Version), counter, blockSize: PerRequest);
        EncryptionAllotment first = await sealing.TakeAsync(1, Ct);
        counter.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<EncryptionAllotment> second = sealing.TakeAsync(1, Ct);
        await WaitUntilAsync(() => counter.Calls == 2);

        first.Dispose();
        counter.LoseNextReply();
        counter.Hold.SetResult();

        using EncryptionAllotment taken = await second;
        taken.Remaining.ShouldBe(PerRequest);
    }

    // #143 (Juniper, JYP4r): while a refill is in flight, a taker never refuses on the capacity last seen: it joins the
    // refill and re-evaluates once it has credited the pool. Here the capacity last seen cannot cover a two-block take, but
    // the in-flight refill's last block plus an allotment returned meanwhile do.
    [Fact]
    public async Task ATakerArrivingDuringARefill_JoinsIt_AndIsNotRefusedOnTheCapacityLastSeen()
    {
        const int Version = 7144;
        var counter = new FakeEncryptionCounter();
        counter.Provision(Version, ReplayFactSealing.Limit - (2 * PerRequest));
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(Version), counter, blockSize: PerRequest);
        using var refusals = new RefusalListener();
        EncryptionAllotment held = await sealing.TakeAsync(1, Ct);

        // A small taker starts the last block's refill, held at the counter, then gives up; the refill goes on.
        counter.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gaveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task<EncryptionAllotment> small = sealing.TakeAsync(1, gaveUp.Token);
        await WaitUntilAsync(() => counter.Calls == 2);
        await gaveUp.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => small);

        // Seen: Limit - PerRequest, so two blocks cannot fit; the refill is in flight, so the taker joins it.
        Task<EncryptionAllotment> large = sealing.TakeAsync(2, Ct);
        held.Dispose();
        counter.Hold.SetResult();

        using EncryptionAllotment taken = await large;
        taken.Remaining.ShouldBe(2 * PerRequest);
        refusals.Of(Version, "limit").ShouldBe(0, "no false limit refusal");
    }

    // #143: a refill whose every taker gave up and that then fails is still observed, so its fault never surfaces as an
    // UnobservedTaskException once the task is collected.
    [Fact]
    public async Task ARefillThatFailsAfterEveryTakerCancelled_LeavesNoUnobservedException()
    {
        const int Version = 7145;
        int unobserved = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(inner => inner is PlacementUnavailableException))
            {
                Interlocked.Increment(ref unobserved);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var counter = new FakeEncryptionCounter();
            counter.Provision(Version);
            await AbandonAFailingRefillAsync(counter, Version);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        unobserved.ShouldBe(0);
    }

    // In its own method, so nothing on the test's stack keeps the refill task alive for the collection above.
    private static async Task AbandonAFailingRefillAsync(FakeEncryptionCounter counter, int version)
    {
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(version), counter, blockSize: PerRequest);
        counter.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gaveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task<EncryptionAllotment> taker = sealing.TakeAsync(1, gaveUp.Token);
        await WaitUntilAsync(() => counter.Calls == 1);
        await gaveUp.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => taker);

        using var refusals = new RefusalListener();
        counter.LoseNextReply();
        counter.Hold.SetResult();

        // The refill counts its refusal just before it faults; give it a moment to finish.
        await WaitUntilAsync(() => refusals.Of(version, "unavailable") == 1);
        await Task.Delay(100, Ct);
    }

    // #131: the first time a sealer uses a key version, every refusal reason is reported at 0, so the first refusal is an
    // increase the alert can see.
    [Fact]
    public async Task EveryRefusalReason_StartsAtZero_ForAKeyVersionInUse()
    {
        const int Version = 7141;
        var counter = new FakeEncryptionCounter();
        counter.Provision(Version);
        using var refusals = new RefusalListener();
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(Version), counter);

        using (await sealing.TakeAsync(1, Ct))
        {
        }

        foreach (string reason in new[] { "limit", "missing", "durability", "unavailable" })
        {
            refusals.Reported(Version, reason).ShouldBeTrue(reason);
            refusals.Of(Version, reason).ShouldBe(0, reason);
        }
    }

    // #129 follow-up (a): the shared refill has its own deadline, whatever its takers wait for. A reservation that never
    // answers fails the refill (503) once the deadline passes; its late result counts as used and never enters memory,
    // and a later taker starts a fresh refill.
    [Fact]
    public async Task ARefillWhoseCounterNeverAnswers_FailsAtItsOwnDeadline_AndALaterTakerRefillsAfresh()
    {
        const int Version = 7151;
        var counter = new ScriptedCounter();
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(Version), counter, blockSize: PerRequest, refillTimeout: TimeSpan.FromMilliseconds(200));
        using var refusals = new RefusalListener();

        // The taker itself would wait forever: only the refill's own deadline ends it.
        await Should.ThrowAsync<PlacementUnavailableException>(() => sealing.TakeAsync(1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        refusals.Of(Version, "unavailable").ShouldBe(1);

        counter.Next = Task.FromResult(EncryptionReservation.Granted(2 * PerRequest));
        using (EncryptionAllotment fresh = await sealing.TakeAsync(1, Ct))
        {
            fresh.Remaining.ShouldBe(PerRequest);
        }

        counter.Calls.ShouldBe(2, "a fresh refill, not the hung one");

        // The hung reservation answers late: its block is counted as used and never handed out. Memory holds only the
        // fresh block (returned unused above), so a second take must refill, and that refill fails.
        counter.Hung.SetResult(EncryptionReservation.Granted(PerRequest));
        await Task.Delay(100, Ct);
        counter.Next = Task.FromException<EncryptionReservation>(new PlacementUnavailableException());
        using EncryptionAllotment fromTheFreshBlock = await sealing.TakeAsync(1, Ct);
        await Should.ThrowAsync<PlacementUnavailableException>(() => sealing.TakeAsync(1, Ct));
        counter.Calls.ShouldBe(3);
    }

    [Fact]
    public async Task ABlockMayBeReservedUpToTheLimitExactly()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1, ReplayFactSealing.Limit - 8);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 8);

        using EncryptionAllotment allotment = await sealing.TakeAsync(2, Ct);

        counter.Reserved(1).ShouldBe(ReplayFactSealing.Limit);
        await Should.ThrowAsync<PlacementUnavailableException>(() => sealing.TakeAsync(1, Ct));
    }

    [Fact]
    public async Task ABudgetLargerThanABlock_RefillsUntilItFits()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 1);

        using EncryptionAllotment allotment = await sealing.TakeAsync(1, Ct);

        allotment.Remaining.ShouldBe(PerRequest);
        counter.Calls.ShouldBe(PerRequest);
    }

    [Fact]
    public async Task TheCountedProtector_SealsOnlyWithinItsAllotment_AndUnderItsKeyVersion()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(1, 2), counter, blockSize: 1024);
        using EncryptionAllotment allotment = await sealing.TakeAsync(1, Ct);
        IReplayFactProtector counted = allotment.Protector;

        counted.CurrentKeyVersion.ShouldBe(1);
        Should.Throw<CryptographicException>(() => counted.Seal(2, Plaintext, AssociatedData));
        for (int i = 0; i < PerRequest; i++)
        {
            byte[] sealedFacts = counted.Seal(1, Plaintext, AssociatedData);
            counted.Open(1, sealedFacts, AssociatedData).ShouldBe(Plaintext);
        }

        allotment.Remaining.ShouldBe(0);
        Should.Throw<CryptographicException>(() => counted.Seal(1, Plaintext, AssociatedData));
    }

    [Fact]
    public async Task ADisposedAllotment_SealsNothing()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 1024);
        EncryptionAllotment allotment = await sealing.TakeAsync(1, Ct);

        allotment.Dispose();

        Should.Throw<CryptographicException>(() => allotment.Protector.Seal(1, Plaintext, AssociatedData));
    }

    [Fact]
    public async Task AnUnusedAllotment_ReturnsToMemory_OnlyWhenNoEncryptionStarted()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1);

        // A block of exactly two requests' budgets.
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 2 * PerRequest);

        // Never started: the whole allotment returns, so the block still serves two more requests.
        (await sealing.TakeAsync(1, Ct)).Dispose();
        using (await sealing.TakeAsync(1, Ct))
        using (await sealing.TakeAsync(1, Ct))
        {
            counter.Calls.ShouldBe(1);
        }

        // Neither allotment above started either, so the block is whole again. Started: even one encryption keeps the
        // rest of its allotment counted as used, so the block serves only one more request before the next refill.
        using (EncryptionAllotment started = await sealing.TakeAsync(1, Ct))
        {
            started.Protector.Seal(1, Plaintext, AssociatedData);
        }

        using (await sealing.TakeAsync(1, Ct))
        {
            counter.Calls.ShouldBe(1);
        }

        using (await sealing.TakeAsync(1, Ct))
        using (await sealing.TakeAsync(1, Ct))
        {
            counter.Calls.ShouldBe(2, "the started allotment's remainder was not returned");
        }
    }

    [Fact]
    public async Task ASealThatFails_StillCountsAsStarted()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1);
        var sealing = new ReplayFactSealing(new FailingProtector(), counter, blockSize: PerRequest);

        using (EncryptionAllotment allotment = await sealing.TakeAsync(1, Ct))
        {
            Should.Throw<CryptographicException>(() => allotment.Protector.Seal(1, Plaintext, AssociatedData));
        }

        using (await sealing.TakeAsync(1, Ct))
        {
            counter.Calls.ShouldBe(2, "a nonce may have been drawn, so the allotment was not returned");
        }
    }

    [Fact]
    public void TheOpener_OpensButNeverSeals()
    {
        var protector = new TestReplayFactProtector();
        var sealing = new ReplayFactSealing(protector, new FakeEncryptionCounter(), blockSize: 1024);
        byte[] sealedFacts = protector.Seal(1, Plaintext, AssociatedData);

        sealing.Opener.Open(1, sealedFacts, AssociatedData).ShouldBe(Plaintext);
        Should.Throw<InvalidOperationException>(() => sealing.Opener.Seal(1, Plaintext, AssociatedData));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(ReplayFactSealing.MaxBlockSize + 1)]
    public void ABlockSizeOutsideItsBound_IsRefused(int blockSize)
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => new ReplayFactSealing(new TestReplayFactProtector(), new FakeEncryptionCounter(), blockSize));
    }

    // #151 (Copilot Jagjr): a refill timeout outside the placement timeout bound (above zero, at most ten minutes) is refused
    // at construction, never when a refill first uses it, where TimeSpan.MaxValue would escape as ArgumentOutOfRangeException
    // instead of the 503.
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(6_000_000_001L)]
    [InlineData(long.MaxValue)]
    public void ARefillTimeoutOutsideTheBound_IsRefused(long ticks)
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => new ReplayFactSealing(new TestReplayFactProtector(), new FakeEncryptionCounter(), refillTimeout: TimeSpan.FromTicks(ticks)))
            .ParamName.ShouldBe("refillTimeout");
        _ = new ReplayFactSealing(new TestReplayFactProtector(), new FakeEncryptionCounter(), refillTimeout: PlacementTimeouts.Max);
    }

    [Theory]
    [InlineData(ReplayFactSealing.MinBlockSize)]
    [InlineData(ReplayFactSealing.DefaultBlockSize)]
    [InlineData(ReplayFactSealing.MaxBlockSize)]
    public void ABlockSizeWithinItsBound_IsAccepted(int blockSize)
    {
        Should.NotThrow(() => new ReplayFactSealing(new TestReplayFactProtector(), new FakeEncryptionCounter(), blockSize));
    }

    [Fact]
    public async Task ARequestWithNoEncryption_IsRefused()
    {
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), new FakeEncryptionCounter(), blockSize: 1024);

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => sealing.TakeAsync(0, Ct));
    }

    [Fact]
    public async Task TheReservedGauge_ReportsEachKeyVersionsCount_ForTheAlertAtTwoToThe27()
    {
        const int Version = 7102;
        var counter = new FakeEncryptionCounter();
        counter.Provision(Version, ReplayFactSealing.AlertThreshold - 8);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(Version), counter, blockSize: 8);

        using (await sealing.TakeAsync(1, Ct))
        {
            ObserveReserved(Version).ShouldBe(ReplayFactSealing.AlertThreshold);
        }

        GC.KeepAlive(sealing);
    }

    // The gauge reports only the version a sealer currently seals under: after a rotation the old version disappears from
    // the observation, so its rotation alert clears, and the new one appears once it has been refilled.
    [Fact]
    public async Task TheReservedGauge_FollowsTheCurrentKeyVersion_AcrossARotation()
    {
        const int Old = 7103;
        const int New = 7104;
        var counter = new FakeEncryptionCounter();
        counter.Provision(Old, ReplayFactSealing.AlertThreshold - 8);
        counter.Provision(New);
        var protector = new RotatingProtector(Old, New);
        var sealing = new ReplayFactSealing(protector, counter, blockSize: 8);
        (await sealing.TakeAsync(1, Ct)).Dispose();
        ObserveReserved(Old).ShouldBe(ReplayFactSealing.AlertThreshold);

        protector.Current = New;

        ObserveReserved(Old).ShouldBeNull("the old version is no longer current");
        ObserveReserved(New).ShouldBeNull("the new version has not been refilled yet");
        (await sealing.TakeAsync(1, Ct)).Dispose();
        ObserveReserved(New).ShouldBe(8);
        ObserveReserved(Old).ShouldBeNull();
        GC.KeepAlive(sealing);
    }

    // A budget no key version can hold is refused before the pool or the counter is touched.
    [Fact]
    public async Task ABudgetAboveTheLimit_IsRefused_BeforeAnythingIsReserved()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1);
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: ReplayFactSealing.MaxBlockSize);
        int overLimit = checked((int)(ReplayFactSealing.Limit / PerRequest) + 1);

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => sealing.TakeAsync(overLimit, Ct));

        counter.Calls.ShouldBe(0);
        counter.Reserved(1).ShouldBe(0);
    }

    [Fact]
    public async Task AnAllotment_KnowsWhichSealerIssuedIt()
    {
        var counter = new FakeEncryptionCounter();
        counter.Provision(1);
        var issuer = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 1024);
        var other = new ReplayFactSealing(new TestReplayFactProtector(), counter, blockSize: 1024);

        using EncryptionAllotment allotment = await issuer.TakeAsync(1, Ct);

        allotment.IsIssuedBy(issuer).ShouldBeTrue();
        allotment.IsIssuedBy(other).ShouldBeFalse();
    }

    private static long? ObserveReserved(int keyVersion)
    {
        long? observed = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == FederationTelemetry.Name && instrument.Name == ReplayFactSealing.ReservedMetricName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "key_version" && tag.Value is int version && version == keyVersion)
                {
                    observed = value;
                }
            }
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return observed;
    }

    /// <summary>Counts refusals by key version and reason while it lives.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(5, deadline.Token);
        }
    }

    // #151 (Copilot Jagj1): the refill's deadline runs from before the counter is called, so a counter that blocks before
    // returning its task (breaking IEncryptionCounter's contract) cannot outlive it unnoticed. A grant that completes after
    // the deadline has fired is refused: its block stays counted and nothing is credited, so a later taker refills afresh.
    // Deterministic: the counter blocks until it sees the refill's own deadline token cancelled, so the deadline has fired
    // before the grant returns, whatever the load. (The deadline is a timer: under load it can fire later than its nominal
    // time, and a grant returning before it fires is credited, which is safe, since the block is durably counted. Racing a
    // wall-clock sleep against that timer is what made this test flaky.)
    [Fact]
    public async Task AGrantThatArrivesAfterTheRefillDeadline_IsRefused_AndNotCredited()
    {
        const int Version = 7152;
        var counter = new BlockingUntilTheDeadlineCounter();
        var sealing = new ReplayFactSealing(new TestReplayFactProtector(Version), counter, blockSize: PerRequest, refillTimeout: TimeSpan.FromMilliseconds(100));
        using var refusals = new RefusalListener();

        await Should.ThrowAsync<PlacementUnavailableException>(() => sealing.TakeAsync(1, Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct));
        counter.SawTheDeadline.ShouldBeTrue("the grant was returned only after the refill's deadline had fired");
        refusals.Of(Version, "unavailable").ShouldBe(1);

        // The late block was never credited, so the next take must refill afresh. That refill answers at once; only under
        // extreme load could it, too, outlive its 100 ms deadline, so its own outcome is checked only when it is granted.
        EncryptionAllotment? fresh = null;
        try
        {
            fresh = await sealing.TakeAsync(1, Ct);
        }
        catch (PlacementUnavailableException)
        {
            // A fresh refill that itself ran past its deadline: still a second call, which is what this asserts.
        }

        using (fresh)
        {
            fresh?.Remaining.ShouldBe(PerRequest);
        }

        counter.Calls.ShouldBe(2, "the late block was never credited, so the taker refilled afresh");
    }

    // A counter whose first reservation blocks the calling thread until the refill's deadline token is cancelled (so the
    // deadline has definitely fired; at most 30 seconds), then returns a grant: a counter that breaks IEncryptionCounter's
    // contract to return its task promptly. Later reservations answer at once.
    private sealed class BlockingUntilTheDeadlineCounter : IEncryptionCounter
    {
        private int _calls;
        private volatile bool _sawTheDeadline;

        public int Calls => Volatile.Read(ref _calls);

        public bool SawTheDeadline => _sawTheDeadline;

        public Task<EncryptionReservation> ReserveAsync(int keyVersion, int count, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                _sawTheDeadline = cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            }

            return Task.FromResult(EncryptionReservation.Granted((long)call * count));
        }
    }

    // A counter whose first reservation never answers on its own (it ignores cancellation), and whose later ones return Next.
    private sealed class ScriptedCounter : IEncryptionCounter
    {
        private int _calls;

        public TaskCompletionSource<EncryptionReservation> Hung { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<EncryptionReservation>? Next { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public Task<EncryptionReservation> ReserveAsync(int keyVersion, int count, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _calls) == 1 ? Hung.Task : Next ?? throw new InvalidOperationException("No scripted reservation.");
    }

    private sealed class RefusalListener : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Dictionary<(int, string), long> _counts = [];
        private readonly HashSet<(int, string)> _reported = [];

        public bool Reported(int keyVersion, string reason)
        {
            lock (_counts)
            {
                return _reported.Contains((keyVersion, reason));
            }
        }

        public RefusalListener()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == FederationTelemetry.Name && instrument.Name == ReplayFactSealing.RefusalsMetricName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                int? version = null;
                string? reason = null;
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    version = tag.Key == "key_version" && tag.Value is int v ? v : version;
                    reason = tag.Key == "reason" && tag.Value is string r ? r : reason;
                }

                if (version is int keyVersion && reason is not null)
                {
                    lock (_counts)
                    {
                        _reported.Add((keyVersion, reason));
                        _counts[(keyVersion, reason)] = _counts.GetValueOrDefault((keyVersion, reason)) + value;
                    }
                }
            });
            _listener.Start();
        }

        public long Of(int keyVersion, string reason)
        {
            lock (_counts)
            {
                return _counts.GetValueOrDefault((keyVersion, reason));
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>A protector over two key versions whose current version the test moves.</summary>
    private sealed class RotatingProtector(int current, int next) : IReplayFactProtector
    {
        private readonly TestReplayFactProtector _inner = new(current, current, next);

        public int Current { get; set; } = current;

        public int CurrentKeyVersion => Current;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => _inner.Seal(keyVersion, plaintext, associatedData);

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => _inner.Open(keyVersion, sealedFacts, associatedData);
    }

    /// <summary>A protector whose sealing always fails.</summary>
    private sealed class FailingProtector : IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => throw new CryptographicException();

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw new CryptographicException();
    }
}
