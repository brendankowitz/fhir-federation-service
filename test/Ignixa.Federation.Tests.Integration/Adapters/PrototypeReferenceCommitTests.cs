using System.Collections.Concurrent;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Adapters;

/// <summary>
/// The witnessed admission as the composed refresher reports it: its log comes from the registration, the router carries its
/// own meter, and a commit that the publication lock declines is reported rather than silent.
/// </summary>
public sealed class PrototypeReferenceCommitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Evidence replaced after admission returned but before installation is refused under the publication lock; a witnessed
    /// admission then logs the stale owner, sanitized, and the install never runs. The refresh replaces both owners, and the
    /// one named is the first by shard id whichever order the registry lists them in.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvidenceReplacedBetweenReturnAndCommit_IsDeclined_AndLogged(bool westFirst)
    {
        await using var rig = await LoggedRig.StartAsync(westFirst: westFirst);
        PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull();
        admission.ReadableResourceTypes.Length.ShouldBe(2, "the witnessed view");

        await rig.RefreshAsync();
        int installed = 0;

        admission.TryCommitIfCurrent(() => installed++).ShouldBeFalse();

        installed.ShouldBe(0);
        (string Category, LogLevel Level, string Message) declined = rig.Logs.Entries.Where(e => e.Message.Contains("EvidenceReplaced", StringComparison.Ordinal)).ShouldHaveSingleItem();
        declined.Level.ShouldBe(LogLevel.Warning);
        declined.Message.ShouldContain("probe EvidenceReplaced failed on shard east (k7q2) against shard west (p5w8)");
        declined.Message.ShouldNotContain("127.0.0.1");
    }

    /// <summary>Evidence replaced while the witness probes run refuses the admission, and the warning names the witness pair.</summary>
    [Fact]
    public async Task EvidenceReplacedDuringTheProbes_IsLoggedWithTheWitnessPair()
    {
        await using var rig = await LoggedRig.StartAsync();
        // The run starts a minute before the next sweep, so the refresh it waits for lands well within its own deadline.
        rig.Clock.Advance(TimeSpan.FromMinutes(9));
        int triggered = 0;
        rig.World.BeforeHead = (_, request) => request.Target.Contains("subject=", StringComparison.Ordinal) && Interlocked.Exchange(ref triggered, 1) == 0
            ? _ => rig.RefreshAsync()
            : null;

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        (string Category, LogLevel Level, string Message) replaced = rig.Logs.Entries.Where(e => e.Message.Contains("EvidenceReplaced", StringComparison.Ordinal)).ShouldHaveSingleItem();
        replaced.Level.ShouldBe(LogLevel.Warning);
        replaced.Message.ShouldContain("probe EvidenceReplaced failed on shard east (k7q2) against shard west (p5w8)");
    }

    /// <summary>Every reference-certification exchange goes through the run's own meter, never the router's.</summary>
    [Fact]
    public async Task EveryReferenceExchange_IsChargedToTheRunNotTheRouter()
    {
        await using var rig = await LoggedRig.StartAsync();

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldNotBeNull().ReadableResourceTypes.Length.ShouldBe(2);

        // The router's own meter sees only the metadata fetch and the five Patient-view probe exchanges per shard.
        rig.RouterSends.ShouldBe(new Dictionary<string, int> { ["east"] = 6, ["west"] = 6 }, ignoreOrder: true);
        rig.Owners.East.Requests.Count.ShouldBeGreaterThan(6);
    }

    /// <summary>
    /// The run's byte budget runs out while reading west's Observation inventory, but east's, read first, already proved the
    /// witness set absent: the Patient view with the absence logged, not a budget refusal.
    /// </summary>
    [Fact]
    public async Task ABudgetExhaustedAfterAnotherOwnerProvedAbsence_StillFallsBackToThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync();
        rig.World.East.Observations.RemoveAll(o => o.Id == "e-rel");
        ExhaustTheBudgetOnWest(rig.World);

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("shard east (k7q2)", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
        rig.World.West.Server.Requests.Count(r => r.Target.Contains("Observation", StringComparison.Ordinal)).ShouldBeGreaterThan(40, "west's inventory ran into the budget");
    }

    /// <summary>
    /// East holds every inexpensive witness but only one distinct code, and west's inventory exhausts the byte budget: east's
    /// completed inventory already rules out the code pair, so the Patient view is kept without another request.
    /// </summary>
    [Fact]
    public async Task ABudgetExhaustedAfterAnotherOwnerProvedCodeAbsence_StillFallsBackToThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync();
        List<StoredObservation> east = rig.World.East.Observations;
        for (int i = 0; i < east.Count; i++)
        {
            east[i] = east[i] with { Codes = ["c-one"] };
        }

        ExhaustTheBudgetOnWest(rig.World);

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("shard east (k7q2) has no complete witness set against shard west (p5w8); missing distinct-codes", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// West's witnesses come before its padding, so the prefix its byte budget let it read already holds a complete witness
    /// set; the expected results cannot be derived from a prefix, so the host stays cold naming the cut owner and its peer.
    /// Inventories are read in shard-id order, so listing west first in the registry changes nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABudgetExhaustedAfterACompleteWitnessSetWasRead_LeavesTheHostCold(bool westFirst)
    {
        await using var rig = await LoggedRig.StartAsync(westFirst: westFirst);
        ExhaustTheBudgetOnWest(rig.World);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe Budget failed on shard west (p5w8) against shard east (k7q2)");
    }

    /// <summary>
    /// After a complete witness set is found, west answers every reference lookup with empty pages and a fresh next link
    /// forever. Empty pages charge no rows and no cursor repeats, so only the run's send ceiling stops the read: the host stays
    /// cold with a Budget warning naming the pair, and the owners saw the run's 2,048 sends and no more than the few the
    /// catalog's own Patient probes send outside the run.
    /// </summary>
    [Fact]
    public async Task VerificationThatReachesTheSendCeiling_LeavesTheHostCold()
    {
        await using var rig = await LoggedRig.StartAsync(world => world.West.EmptyEndlessReferenceLookups = true);
        int before = rig.World.East.Server.Requests.Count + rig.World.West.Server.Requests.Count;

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        int sent = rig.World.East.Server.Requests.Count + rig.World.West.Server.Requests.Count - before;
        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe Budget failed on shard west (p5w8) against shard east (k7q2)");
        sent.ShouldBeInRange(2048, 2048 + 64, logs);
    }

    /// <summary>
    /// After a complete witness set is found, the run's clock passes its elapsed ceiling while west answers the first reference
    /// lookup: the run's deadline, kept on the refresher's clock, cancels the exchange, so the host stays cold with a Budget
    /// warning naming the pair.
    /// </summary>
    [Fact]
    public async Task VerificationThatOutlivesTheRunDeadline_LeavesTheHostCold()
    {
        await using var rig = await LoggedRig.StartAsync();
        int advanced = 0;
        rig.World.BeforeHead = (owner, request) =>
            owner == rig.World.West && request.Target.Contains("subject=", StringComparison.Ordinal) && Interlocked.Exchange(ref advanced, 1) == 0
                ? _ =>
                {
                    // Past the run's four-minute elapsed ceiling, short of the refresher's ten-minute interval.
                    rig.Clock.Advance(TimeSpan.FromMinutes(5));
                    return Task.CompletedTask;
                }
                : null;

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        advanced.ShouldBe(1);
        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldBeNull(logs);
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe Budget failed on shard west (p5w8) against shard east (k7q2)");
    }

    /// <summary>
    /// The caller cancels while west answers the first reference lookup: that is the caller's cancellation, which propagates,
    /// never the run's deadline, so nothing is refused or logged as a Budget failure.
    /// </summary>
    [Fact]
    public async Task ACallerCancellationDuringVerification_Propagates_AndIsNotABudgetFailure()
    {
        await using var rig = await LoggedRig.StartAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        int cancelled = 0;
        rig.World.BeforeHead = (owner, request) =>
            owner == rig.World.West && request.Target.Contains("subject=", StringComparison.Ordinal) && Interlocked.Exchange(ref cancelled, 1) == 0
                ? _ => caller.CancelAsync()
                : null;

        await Should.ThrowAsync<OperationCanceledException>(() => PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, caller.Token));

        cancelled.ShouldBe(1);
        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.ShouldNotContain(e => e.Message.Contains("probe Budget", StringComparison.Ordinal), logs);
    }

    /// <summary>
    /// East's inventory is row-capped and its read rows carry one code; west then exhausts the byte budget. East's unread tail
    /// could still hold a qualifying code pair, so nothing proves absence and no complete set was found: the Patient view with
    /// a truncation warning, never the absence information.
    /// </summary>
    [Fact]
    public async Task ABudgetExhaustedByOnePeer_DoesNotLetAnotherOwnersTruncatedInventoryProveCodeAbsence()
    {
        await using var rig = await LoggedRig.StartAsync();
        List<StoredObservation> east = rig.World.East.Observations;
        for (int i = 0; i < east.Count; i++)
        {
            east[i] = east[i] with { Codes = ["c-one"] };
        }

        for (int i = 0; i < 70; i++)
        {
            rig.World.East.AddObservation($"e-fill-{i:00}", null, "c-one");
        }

        ExhaustTheBudgetOnWest(rig.World);

        ShouldKeepThePatientViewWithABudgetWarning(
            rig, await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct), "shard east (k7q2) against shard west (p5w8); partial witnesses seen: yes");
    }

    /// <summary>
    /// East holds the shared Patient and another, y, with witnesses only for y; west's Patient inventory is row-capped before
    /// y, and west then exhausts the byte budget. East's missing witness for the shared Patient does not rule the pair out:
    /// west's unread Patient tail could hold y. The Patient view with a truncation warning, never the absence information.
    /// </summary>
    [Fact]
    public async Task ABudgetExhaustedByAPeerWithATruncatedPatientInventory_DoesNotRuleThePairOut()
    {
        await using var rig = await LoggedRig.StartAsync();
        WitnessOwner east = rig.World.East;
        WitnessOwner west = rig.World.West;
        east.Observations.RemoveAll(o => o.Id == "e-rel");
        east.AddPatient("y", "Yew", "Zed");
        east.AddObservation("e-y-rel", "Patient/y", "c-e-y-rel");
        east.AddObservation("e-y-own", $"{east.BaseUrl}/Patient/y", "c-e-y-own");
        east.AddObservation("e-y-for", $"{west.BaseUrl}/Patient/y", "c-e-y-for");
        for (int i = 0; i < 70; i++)
        {
            west.AddPatient($"wf-{i:00}", "Filler", "Fay");
        }

        west.AddPatient("y", "Yew", "Ida");
        ExhaustTheBudgetOnWest(rig.World);

        ShouldKeepThePatientViewWithABudgetWarning(
            rig, await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct), "shard west (p5w8) against shard east (k7q2); partial witnesses seen: yes");
    }

    /// <summary>
    /// West's Patient inventory runs into the byte budget while east's, read in full, holds only the shared Patient and one
    /// other: east alone proves no witness set can exist, so the Patient view is kept as proven absence, not as a bound.
    /// </summary>
    [Fact]
    public async Task APatientBudgetRunOut_AfterACompletedSmallPatientInventory_IsProvenAbsence()
    {
        await using var rig = await LoggedRig.StartAsync();
        rig.World.East.Patients.RemoveAll(p => p.Id == "ep3");
        ExhaustThePatientBudgetOnWest(rig.World);

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("no witnesses (complete inventory); shard east (k7q2) has no complete witness set against shard west (p5w8); missing patient-alternatives", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// The same run out with east holding three Patients: nothing read proves the witnesses absent, so the Patient view is kept
    /// with a warning that no witness set was found before the probe budget ran out.
    /// </summary>
    [Fact]
    public async Task APatientBudgetRunOut_WithoutASmallPatientInventory_IsABoundNotAbsence()
    {
        await using var rig = await LoggedRig.StartAsync();
        ExhaustThePatientBudgetOnWest(rig.World);

        ShouldKeepThePatientViewWithABudgetWarning(
            rig, await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct), "shard east (k7q2) against shard west (p5w8); partial witnesses seen: yes");
    }

    /// <summary>A credential outage while reading an inventory is not a bound: the host stays cold, naming the owner read.</summary>
    [Fact]
    public async Task ACredentialOutageDuringTheInventory_LeavesTheHostCold()
    {
        await using var rig = await LoggedRig.StartAsync();
        int armed = 0;
        rig.World.BeforeHead = (_, request) =>
        {
            if (request.Target == "/fhir/Observation?_count=1")
            {
                Interlocked.Exchange(ref armed, 1);
            }

            return null;
        };
        rig.Credentials.Acquire = _ => Volatile.Read(ref armed) == 1
            ? throw new ShardCredentialException(ShardCredentialFailure.TokenUnavailable)
            : ValueTask.FromResult(SyntheticCredentials.Token);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe Inventory failed on shard east (k7q2)");
        rig.Logs.Entries.ShouldNotContain(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));
    }

    /// <summary>
    /// Evidence replaced while the inventory is read leaves the host cold even when the run would keep the Patient view, and
    /// the warning names the replaced owner and its pair.
    /// </summary>
    [Fact]
    public async Task EvidenceReplacedDuringTheInventory_LeavesTheHostCold_AndIsLogged()
    {
        await using var rig = await LoggedRig.StartAsync();
        // The run starts a minute before the next sweep, so the refresh it waits for lands well within its own deadline.
        rig.Clock.Advance(TimeSpan.FromMinutes(9));
        rig.World.East.Observations.RemoveAll(o => o.Id == "e-rel");
        int triggered = 0;
        rig.World.BeforeHead = (_, request) => request.Target == "/fhir/Observation?_count=1" && Interlocked.Exchange(ref triggered, 1) == 0
            ? _ => rig.RefreshAsync()
            : null;

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        triggered.ShouldBe(1);
        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe EvidenceReplaced failed on shard east (k7q2) against shard west (p5w8)");
        rig.Logs.Entries.ShouldNotContain(e => e.Message.Contains("admitted", StringComparison.Ordinal), logs);
    }

    /// <summary>
    /// Both owners hold the shared Patient, but east's Patient inventory, read to its end, holds only one other Patient: no
    /// witness set can exist, which is settled from the Patient inventories alone, before any Observation is read.
    /// </summary>
    [Fact]
    public async Task ACompletedTwoPatientInventory_SettlesThePatientView_BeforeAnyObservationIo()
    {
        await using var rig = await LoggedRig.StartAsync();
        rig.World.East.Patients.RemoveAll(p => p.Id == "ep3");

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("shard east (k7q2) has no complete witness set against shard west (p5w8); missing patient-alternatives", customMessage: logs);
        rig.Owners.East.Requests.Concat(rig.Owners.West.Requests).ShouldAllBe(r => !r.Target.Contains("Observation", StringComparison.Ordinal));
    }

    /// <summary>
    /// West's first inventory page holds far more rows than its <c>_count</c> and than the run may read in total. The page
    /// breaks the page-size contract before any of its rows are charged, so the read is a contract failure, never a budget
    /// bound that would keep the Patient view.
    /// </summary>
    [Fact]
    public async Task AnInventoryPageOverBothItsCountAndTheRowBudget_IsAContractFailure()
    {
        await using var rig = await LoggedRig.StartAsync(world => world.West.FloodsInventoryFirstPage = true);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe Inventory failed on shard west (p5w8)");
        logs.ShouldNotContain("without Observation reference paths", customMessage: logs);
    }

    /// <summary>
    /// East stores a subject the gateway's classifier reads as invalid (<c>Patient/</c>), and west's inventory exhausts the
    /// budget before any of its witnesses: the invalid reference is rejected when its row arrives, so the run is a contract
    /// failure, never a truncation bound.
    /// </summary>
    [Fact]
    public async Task AnInvalidReferenceReadBeforeTheBudgetRunsOut_IsAContractFailure()
    {
        await using var rig = await LoggedRig.StartAsync();
        rig.World.East.AddObservation("e-invalid", "Patient/", "c-e-invalid");
        string padding = new('x', 600_000);
        rig.World.West.Observations.InsertRange(0, Enumerable.Range(0, 60).Select(i =>
            new StoredObservation($"pad-{i:00}", null, ["c-pad"], "2026-01-01T10:00:00Z") { Padding = padding }));

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe Inventory failed on shard east (k7q2)");
        logs.ShouldNotContain("without Observation reference paths", customMessage: logs);
    }

    /// <summary>
    /// East stores a subject reference that is not a string, and west's inventory exhausts the budget before any of its
    /// witnesses: the malformed row is rejected when it arrives, so the run is a contract failure, never a truncation bound.
    /// </summary>
    [Fact]
    public async Task AMalformedSubjectReadBeforeTheBudgetRunsOut_IsAContractFailure()
    {
        await using var rig = await LoggedRig.StartAsync();
        rig.World.East.Observations.Add(new StoredObservation("e-num", null, ["c-e-num"], "2026-01-01T09:00:00Z") { RawSubject = "42" });
        string padding = new('x', 600_000);
        rig.World.West.Observations.InsertRange(0, Enumerable.Range(0, 60).Select(i =>
            new StoredObservation($"pad-{i:00}", null, ["c-pad"], "2026-01-01T10:00:00Z") { Padding = padding }));

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe Inventory failed on shard east (k7q2)");
        logs.ShouldNotContain("without Observation reference paths", customMessage: logs);
    }

    /// <summary>
    /// A source that no longer references enough ids under two owners' bases cannot draw a list of some composition with an
    /// excluded same-id row per arm: the witness set is incomplete, so the Patient view is kept with that composition named.
    /// </summary>
    [Theory]
    [InlineData("e-x2|e-x3", "shard east (k7q2) has no complete witness set against shard west (p5w8); missing reference-list own,own")]
    [InlineData("w-x3|w-fx3", "shard west (p5w8) has no complete witness set against shard east (k7q2); missing reference-list own,own,own")]
    public async Task ASourceWithoutThreeDistinguishableArms_KeepsThePatientView(string removed, string logged)
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            string[] ids = removed.Split('|');
            world.East.Observations.RemoveAll(o => ids.Contains(o.Id));
            world.West.Observations.RemoveAll(o => ids.Contains(o.Id));
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain(logged, customMessage: logs);
    }

    /// <summary>
    /// The forward-chain probe's name has more witnesses than the certified bound, and east's id-only witness search
    /// (<c>_elements=id</c>) returns one more Patient than the ordinary name search: both sets are over the bound, so the
    /// chain is refused at the primary stage either way, but the witness search found the wrong keys. The host stays cold.
    /// </summary>
    [Fact]
    public async Task AnOverBoundWitnessSearchWithOtherKeys_IsNotTakenForTheBoundsRefusal()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.Patients[0] = world.East.Patients[0] with { Family = "Willow" };
            world.West.Patients[0] = world.West.Patients[0] with { Family = "Willow" };
            world.East.AddPatient("willow-1", "Willow", "Lu");
            world.East.AddPatient("willow-2", "Willow", "Lo");
            world.East.ProjectedPatientSearchAddsAPatient = true;
        });

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe ForwardChain failed on shard east (k7q2) against shard west (p5w8)");
    }

    /// <summary>
    /// The forward-chain probe's name has more witnesses than the certified bound, and east answers the resolver's own id-only
    /// witness search with one Patient too many, but every later repeat of it correctly. The keys that caused the refusal are
    /// the ones the resolver read, so a clean repeat proves nothing: the host stays cold.
    /// </summary>
    [Fact]
    public async Task AnOverBoundWitnessSearchWrongOnlyWhenTheResolverSentIt_IsNotTakenForTheBoundsRefusal()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.Patients[0] = world.East.Patients[0] with { Family = "Willow" };
            world.West.Patients[0] = world.West.Patients[0] with { Family = "Willow" };
            world.East.AddPatient("willow-1", "Willow", "Lu");
            world.East.AddPatient("willow-2", "Willow", "Lo");
            world.East.FirstProjectedPatientSearchAddsAPatient = true;
        });

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe ForwardChain failed on shard east (k7q2) against shard west (p5w8)");
    }
    /// <summary>
    /// The forward-chain probe's name has more witnesses than the certified bound, and every owner's wire limit admits the
    /// ordinary name lookup but not the chain's witness request (<c>_elements=id</c>). The chain is refused at the witness
    /// stage, not by the bound at the primary stage, so nothing is proven: the host stays cold.
    /// </summary>
    [Fact]
    public async Task AWitnessRequestThatDoesNotFit_IsNotTakenForTheBoundsRefusal()
    {
        string family = new('L', 400);
        int limit = $"/fhir/Patient?name={family}&_count=1".Length + 4;
        await using var rig = await LoggedRig.StartAsync(
            world =>
            {
                world.East.Patients[0] = world.East.Patients[0] with { Family = family };
                world.West.Patients[0] = world.West.Patients[0] with { Family = family };
                world.East.AddPatient("long-1", family, "Lu");
                world.East.AddPatient("long-2", family, "Lo");
            },
            new Dictionary<string, ShardRequestLimits> { ["east"] = new(limit, 8192), ["west"] = new(limit, 8192) });

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe ForwardChain failed on shard east (k7q2) against shard west (p5w8)");
    }

    /// <summary>
    /// West's first Observation cannot be decoded and its inventory then exhausts the byte budget: the row is checked as it
    /// arrives, so the contract failure refuses the run rather than being discarded with the unfinished read.
    /// </summary>
    [Fact]
    public async Task AnUndecodableRowReadBeforeTheBudgetRunsOut_IsAContractFailure()
    {
        await using var rig = await LoggedRig.StartAsync();
        rig.World.West.Observations.Insert(0, new StoredObservation("w-bad", null, ["c-w-bad"], "2026-01-01T00:00:01Z") { RawSubject = "\"\\uD800\"" });
        ExhaustTheBudgetOnWest(rig.World);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe Inventory failed on shard west (p5w8)");
    }

    /// <summary>
    /// East declares only the untyped include and west only the typed one: each passes alone, but the common view plans no
    /// include. With complete live witnesses that is a refusal naming the pair and step, never a silent Patient-only view.
    /// </summary>
    [Fact]
    public async Task MixedIncludeDeclarations_WithCompleteWitnesses_RefuseNamingThePairAndStep()
    {
        await using var rig = await LoggedRig.StartAsync(world => world.East.AdvertisesOnlyUntypedInclude = true);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe ViewPlanning failed on shard east (k7q2) against shard west (p5w8)");
        refused.Message.ShouldNotContain("127.0.0.1");
    }

    /// <summary>Mixed include declarations without a complete witness set are still absence: the Patient view, logged.</summary>
    [Fact]
    public async Task MixedIncludeDeclarations_WithoutCompleteWitnesses_KeepThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.AdvertisesOnlyUntypedInclude = true;
            world.West.Observations.RemoveAll(o => o.Id == "w-for");
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("shard west (p5w8) has no complete witness set against shard east (k7q2); missing foreign-absolute", customMessage: logs);
    }

    /// <summary>
    /// East's wire limit admits every single-key request it receives but not the lookup naming both owners' Patients, so the
    /// revinclude compiler refuses east's request before anything is sent: the warning blames east, not the last owner queried.
    /// </summary>
    [Fact]
    public async Task ARevIncludeLookupThatDoesNotFitOneOwner_BlamesThatOwner()
    {
        int limit;
        await using (LoggedRig measured = await LoggedRig.StartAsync())
        {
            (await PrototypeBackendCatalog.TryAdmitAsync(measured.Router, measured.Refresher, Ct)).ShouldNotBeNull();
            RecordedRequest[] east = [.. measured.Owners.East.Requests];
            int bothKeys = Array.FindIndex(east, r => r.Target.Contains("subject=", StringComparison.Ordinal)
                && (r.Target.Contains(',', StringComparison.Ordinal) || r.Target.Contains("%2C", StringComparison.OrdinalIgnoreCase)));
            bothKeys.ShouldBeGreaterThan(0);
            int before = east[..bothKeys].Max(r => r.Target.Length);
            int needed = east[bothKeys].Target.Length;
            (needed - before).ShouldBeGreaterThan(16, "the two-key lookup is clearly longer than anything east received before it");
            limit = before + ((needed - before) / 2);
        }

        await using var rig = await LoggedRig.StartAsync(limits: new Dictionary<string, ShardRequestLimits> { ["east"] = new(limit, 8192) });

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        (string Category, LogLevel Level, string Message) refused = rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs);
        refused.Message.ShouldContain("probe ReferenceLookup failed on shard east (k7q2) against shard west (p5w8)");
        refused.Message.ShouldNotContain("subject=");
        refused.Message.ShouldNotContain("127.0.0.1");
    }

    // West's Observation inventory outgrows the run's byte budget within its 64-row bound: 700 KB pages after its witness rows,
    // more than 32 MiB before the row bound is reached.
    private static void ExhaustTheBudgetOnWest(ReferenceWitnessWorld world)
    {
        string padding = new('x', 700_000);
        for (int i = 0; i < 60; i++)
        {
            world.West.Observations.Add(new StoredObservation($"pad-{i:00}", null, ["c-pad"], "2026-01-01T10:00:00Z") { Padding = padding });
        }
    }

    // West's Patient inventory outgrows the run's byte budget after its seeded Patients, the shared one first.
    private static void ExhaustThePatientBudgetOnWest(ReferenceWitnessWorld world)
    {
        string padding = new('x', 600_000);
        for (int i = 0; i < 60; i++)
        {
            world.West.Patients.Add(new StoredPatient($"pad-{i:00}", "Pad", "Pat", "2026-01-01T10:00:00Z") { Padding = padding });
        }
    }

    // The Patient view alone, with the one warning a budget-cut inventory gives, and nothing reported as proven absence.
    private static void ShouldKeepThePatientViewWithABudgetWarning(LoggedRig rig, PrototypeBackendAdmission? admission, string pair)
    {
        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain($"no witness set found before the probe budget ran out (truncated); {pair}", customMessage: logs);
        logs.ShouldNotContain("no witnesses (complete inventory)", customMessage: logs);
        logs.ShouldNotContain("admission refused", customMessage: logs);
    }

    private sealed class LoggedRig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly ServiceProvider _services;
        private readonly SendCounter _meter = new();
        private readonly Task _run;
        private readonly DateTimeOffset _started;

        private LoggedRig(Action<ReferenceWitnessWorld>? arrange, IReadOnlyDictionary<string, ShardRequestLimits>? limits, bool westFirst)
        {
            World = new ReferenceWitnessWorld(Owners.East, Owners.West).Seed();
            arrange?.Invoke(World);
            Owners.Override = World.Answer;
            IReadOnlyList<ShardOptions> options = Owners.ShardOptions();
            ShardRegistry registry = ShardRegistry.Create(westFirst ? [.. options.Reverse()] : options, PrototypeBackendCatalog.Profiles);
            Router = PrototypeOwners.CreateRouter(
                registry, Credentials, TimeSpan.FromSeconds(10), 1L << 20, new ShardRequestLimits(8192, 8192), _meter, limits);
            _services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton<IFederationSearchSpecification>(TestSpecifications.R4)
                .AddSingleton<TimeProvider>(Clock)
                .AddLogging(logging => logging.AddProvider(Logs))
                .AddShardCapabilityRefresh((_, shard) => Router.GetClient(shard))
                .BuildServiceProvider();
            Refresher = _services.GetRequiredService<ShardCapabilityRefresher>();
            _started = Clock.GetUtcNow();
            _run = Refresher.RunAsync(_stop.Token);
        }

        public PrototypeOwners Owners { get; } = new();

        public SyntheticCredentials Credentials { get; } = new();

        public ReferenceWitnessWorld World { get; }

        public ManualTimeProvider Clock { get; } = new();

        public CapturedLogs Logs { get; } = new();

        public MultiShardHttpClient Router { get; }

        public ShardCapabilityRefresher Refresher { get; }

        public IReadOnlyDictionary<string, int> RouterSends => _meter.Sends.ToDictionary(p => p.Key.Value, p => p.Value);

        public static async Task<LoggedRig> StartAsync(
            Action<ReferenceWitnessWorld>? arrange = null, IReadOnlyDictionary<string, ShardRequestLimits>? limits = null, bool westFirst = false)
        {
            var rig = new LoggedRig(arrange, limits, westFirst);
            await AdapterRig.UntilAsync(() => rig.Refresher.Current.Shards.Values.All(e => e.Evidence is not null));
            return rig;
        }

        public async Task RefreshAsync()
        {
            ShardCapabilitySnapshot before = Refresher.Current;
            Clock.Advance(AdapterRig.UntilTheNextSweep(Clock, _started));
            await AdapterRig.UntilAsync(() => Refresher.Current.Shards.All(e => !ReferenceEquals(e.Value, before.Shards[e.Key])));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync();
                await _run.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                _stop.Dispose();
                await _services.DisposeAsync();
                Router.Dispose();
                Logs.Dispose();
                await Owners.DisposeAsync();
            }
        }
    }

    private sealed class SendCounter : IShardTransferMeter
    {
        public ConcurrentDictionary<ShardId, int> Sends { get; } = new();

        public void RecordSend(ShardId shard) => Sends.AddOrUpdate(shard, 1, (_, count) => count + 1);

        public void RecordResponseBytes(ShardId shard, int count)
        {
        }
    }
}
