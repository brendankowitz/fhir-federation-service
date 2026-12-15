using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.Probes;
using Ignixa.Federation.Shards.UnitTests.Http;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Probes;

/// <summary>
/// The metered entry points of the strict-handling and replay probes, as a caller with its own budget uses them: every
/// exchange is charged to the supplied meter rather than the client's own, each page read is shown to the caller's observer,
/// and every outcome, credential outage included, is the one the unmetered probe reports for the same answers.
/// </summary>
public sealed class MeteredProbeTests
{
    private const string Sort = "_sort=_lastUpdated&_count=1";
    private const string Early = "2026-01-02T03:00:00Z";
    private const string Late = "2026-01-02T03:30:00Z";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The challenge's answer: a status, or 0 for a searchset that echoes the challenge (a shard that ignored it), or -1 for a
    // transient 503 that the transport retries into a 400.
    public static TheoryData<int, StrictHandlingProbeOutcome> ChallengeAnswers => new()
    {
        { 400, StrictHandlingProbeOutcome.Proven },
        { 422, StrictHandlingProbeOutcome.ChallengeNotProven },
        { 0, StrictHandlingProbeOutcome.ChallengeAccepted },
        { -1, StrictHandlingProbeOutcome.ChallengeNotProven },
    };

    // Strict acquisitions on the metered path: 1 the caller's own metadata fetch, 2 the control, 3 the challenge.
    public static TheoryData<int, StrictHandlingProbeOutcome> StrictOutages => new()
    {
        { 2, StrictHandlingProbeOutcome.ControlFailed },
        { 3, StrictHandlingProbeOutcome.ChallengeNotProven },
    };

    public static TheoryData<int> ReplayOutages => new() { 1, 2, 3 };

    private static void ScriptChallenge(ShardHarness shard, int answer)
    {
        ScriptedResponse[] challenge = answer switch
        {
            0 => [ProbeScript.EchoedChallenge(shard)],
            -1 => [ScriptedResponse.Status(503), ScriptedResponse.Status(400)],
            _ => [ScriptedResponse.Status(answer)],
        };
        shard.Server.Respond([ProbeScript.PatientAdvertisement(), ProbeScript.Control(shard), .. challenge]);
    }

    private static Task<StrictHandlingProbeResult> StrictMeteredAsync(
        ShardHarness shard, ShardCapabilityEvidence advertisement, IShardTransferMeter meter, Action<ShardPage, int>? observe = null) =>
        StrictHandlingProbe.ProbeMeteredAsync(shard.Client, shard.Shard, ShardHarness.Patient, ShardSearchMethod.Get, advertisement, meter, observe, Ct);

    private static Task<LastUpdatedReplayProbeResult> ReplayMeteredAsync(ShardHarness shard, IShardTransferMeter meter, Action<ShardPage, int>? observe = null) =>
        LastUpdatedReplayProbe.ProbeMeteredAsync(shard.Client, shard.Shard, ShardHarness.Patient, ShardSearchMethod.Get, meter, observe, Ct);

    private static string Entry(string id, string at) => Searchsets.Entry(Searchsets.Patient(id, "1", at));

    private static void ScriptReplay(ShardHarness shard, string[] redeemed, string replayed)
    {
        string next = $"{shard.Search}?{Sort}&ct=A";
        shard.Server.Respond(
            ScriptedResponse.Json(Searchsets.Page($"{shard.Search}?{Sort}", next, null, Entry("a1", Early))),
            ScriptedResponse.Json(Searchsets.Page(null, next + "B", null, [.. redeemed])),
            ScriptedResponse.Json(Searchsets.Page(null, next + "C", null, replayed)));
    }

    private static void FailAcquisition(ShardHarness shard, int call) =>
        shard.Credentials.Acquire = _ => shard.Credentials.Calls == call
            ? throw new ShardCredentialException(ShardCredentialFailure.TokenUnavailable)
            : ValueTask.FromResult(SyntheticCredentials.Token);

    [Fact]
    public async Task StrictMetered_ChargesTheSuppliedMeterNotTheClients_AndShowsEachPageWithItsCount()
    {
        await using var shard = ShardHarness.Start();
        ProbeScript.RespondWithChallenge(shard, ScriptedResponse.Status(400));
        ShardCapabilityEvidence advertisement = await shard.Client.GetCapabilitiesAsync(Ct);
        var run = new RecordingMeter();
        var pages = new List<(int Entries, int Most)>();

        StrictHandlingProbeResult result = await StrictMeteredAsync(shard, advertisement, run, (page, most) => pages.Add((page.Entries.Count, most)));

        result.Outcome.ShouldBe(StrictHandlingProbeOutcome.Proven);
        run.Sends.Count.ShouldBe(2, "the control and the challenge");
        run.Bytes.ShouldBeGreaterThan(0);
        shard.Meter.Sends.Count.ShouldBe(1, "only the caller's own metadata fetch used the client's meter");
        pages.ShouldBe([(0, 1)], "the control page; a refused challenge has none");
        shard.Server.Requests.Skip(1).Select(ProbeScript.Wire).ShouldBe(
            [ProbeScript.ControlWire(ShardSearchMethod.Get), ProbeScript.ChallengeWire(ShardSearchMethod.Get)]);
    }

    [Theory]
    [MemberData(nameof(ChallengeAnswers))]
    public async Task StrictMetered_ReachesTheSameOutcomeAsTheUnmeteredProbe(int answer, StrictHandlingProbeOutcome expected)
    {
        await using var unmetered = ShardHarness.Start();
        ScriptChallenge(unmetered, answer);
        await using var metered = ShardHarness.Start();
        ScriptChallenge(metered, answer);
        ShardCapabilityEvidence advertisement = await metered.Client.GetCapabilitiesAsync(Ct);

        StrictHandlingProbeResult plain = await StrictHandlingProbe.ProbeAsync(unmetered.Client, unmetered.Shard, ShardHarness.Patient, ShardSearchMethod.Get, Ct);
        StrictHandlingProbeResult charged = await StrictMeteredAsync(metered, advertisement, new RecordingMeter());

        plain.Outcome.ShouldBe(expected);
        charged.Outcome.ShouldBe(expected);
        metered.Server.Requests.Count.ShouldBe(unmetered.Server.Requests.Count);
    }

    [Theory]
    [MemberData(nameof(StrictOutages))]
    public async Task StrictMetered_ACredentialOutageIsStillThatStagesNegative_AndSendsNothingForIt(int call, StrictHandlingProbeOutcome expected)
    {
        await using var shard = ShardHarness.Start();
        ProbeScript.RespondWithChallenge(shard, ScriptedResponse.Status(400));
        ShardCapabilityEvidence advertisement = await shard.Client.GetCapabilitiesAsync(Ct);
        FailAcquisition(shard, call);
        var run = new RecordingMeter();

        StrictHandlingProbeResult result = await StrictMeteredAsync(shard, advertisement, run);

        result.Outcome.ShouldBe(expected);
        shard.Credentials.Calls.ShouldBe(call, "nothing is acquired or tried after the outage");
        shard.Server.Requests.Count.ShouldBe(call - 1, "the failed exchange itself is never sent");
        run.Sends.Count.ShouldBe(call - 2);
    }

    [Fact]
    public async Task StrictMetered_AnOversizedControlPageRefusedByTheObserver_PropagatesAndNoChallengeIsSent()
    {
        await using var shard = ShardHarness.Start();
        shard.Server.Respond(
            ProbeScript.PatientAdvertisement(),
            ScriptedResponse.Json(Searchsets.Page(shard.Search + "?_count=1", null, null, Entry("a1", Early), Entry("a2", Early))),
            ScriptedResponse.Status(400));
        ShardCapabilityEvidence advertisement = await shard.Client.GetCapabilitiesAsync(Ct);
        var refusal = new ShardFailureException(shard.Shard.Id, ShardFailureReason.ContractViolation, null);

        ShardFailureException thrown = await Should.ThrowAsync<ShardFailureException>(() => StrictMeteredAsync(
            shard, advertisement, new RecordingMeter(), (page, most) => _ = page.Entries.Count > most ? throw refusal : 0));

        thrown.ShouldBeSameAs(refusal);
        shard.Server.Requests.Count.ShouldBe(2, "the metadata fetch and the control; the challenge never followed");
    }

    [Fact]
    public async Task ReplayMetered_ChargesTheSuppliedMeterNotTheClients_AndShowsEachPageWithItsCount()
    {
        await using var shard = ShardHarness.Start();
        ScriptReplay(shard, [Entry("b1", Late)], Entry("b1", Late));
        var run = new RecordingMeter();
        var pages = new List<(int Entries, int Most)>();

        LastUpdatedReplayProbeResult result = await ReplayMeteredAsync(shard, run, (page, most) => pages.Add((page.Entries.Count, most)));

        result.Outcome.ShouldBe(LastUpdatedReplayProbeOutcome.Observed);
        run.Sends.Count.ShouldBe(3);
        shard.Meter.Sends.ShouldBeEmpty();
        int maximum = shard.Shard.Profile.MaxCount;
        pages.ShouldBe([(1, 1), (1, maximum), (1, maximum)]);
    }

    [Fact]
    public async Task ReplayMetered_StopsAtAnUnusableFirstRedemption_AsTheUnmeteredProbeDoes()
    {
        await using var unmetered = ShardHarness.Start();
        ScriptReplay(unmetered, [], Entry("b1", Late));
        await using var metered = ShardHarness.Start();
        ScriptReplay(metered, [], Entry("b1", Late));

        LastUpdatedReplayProbeResult plain = await LastUpdatedReplayProbe.ProbeAsync(unmetered.Client, unmetered.Shard, ShardHarness.Patient, ShardSearchMethod.Get, Ct);
        LastUpdatedReplayProbeResult charged = await ReplayMeteredAsync(metered, new RecordingMeter());

        plain.Outcome.ShouldBe(LastUpdatedReplayProbeOutcome.InsufficientRows);
        charged.Outcome.ShouldBe(LastUpdatedReplayProbeOutcome.InsufficientRows);
        metered.Server.Requests.Count.ShouldBe(2, "the cursor is not redeemed a second time");
        unmetered.Server.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ReplayMetered_AReplayThatDiffersOnlyInItsBytes_DiffersAsInTheUnmeteredProbe()
    {
        string reformatted = Searchsets.Entry(Searchsets.Patient("b1", "1", Late).Replace("{\"resourceType\"", "{ \"resourceType\"", StringComparison.Ordinal));
        await using var unmetered = ShardHarness.Start();
        ScriptReplay(unmetered, [Entry("b1", Late)], reformatted);
        await using var metered = ShardHarness.Start();
        ScriptReplay(metered, [Entry("b1", Late)], reformatted);

        LastUpdatedReplayProbeResult plain = await LastUpdatedReplayProbe.ProbeAsync(unmetered.Client, unmetered.Shard, ShardHarness.Patient, ShardSearchMethod.Get, Ct);
        LastUpdatedReplayProbeResult charged = await ReplayMeteredAsync(metered, new RecordingMeter());

        plain.Outcome.ShouldBe(LastUpdatedReplayProbeOutcome.ReplayDiffered);
        charged.Outcome.ShouldBe(LastUpdatedReplayProbeOutcome.ReplayDiffered);
    }

    [Theory]
    [MemberData(nameof(ReplayOutages))]
    public async Task ReplayMetered_ACredentialOutageIsStillAFailedRead_AndSendsNothingForIt(int call)
    {
        await using var shard = ShardHarness.Start();
        ScriptReplay(shard, [Entry("b1", Late)], Entry("b1", Late));
        FailAcquisition(shard, call);
        var run = new RecordingMeter();

        LastUpdatedReplayProbeResult result = await ReplayMeteredAsync(shard, run);

        result.Outcome.ShouldBe(LastUpdatedReplayProbeOutcome.ReadFailed);
        shard.Server.Requests.Count.ShouldBe(call - 1);
        run.Sends.Count.ShouldBe(call - 1);
    }
}
