using System.Collections.Concurrent;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Oracle;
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
    private static readonly ResourceType Observation = ResourceType.Parse("Observation");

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

    /// <summary>
    /// West answers its metadata with a server error, so it publishes a failure instead of evidence: the rig's startup fails at
    /// once and disposes what it started before it throws.
    /// </summary>
    [Fact]
    public async Task AStartupWhoseOwnerPublishesAFailure_FailsFast_AndDisposesTheRig()
    {
        LoggedRig? started = null;

        InvalidOperationException failed = await Should.ThrowAsync<InvalidOperationException>(() => LoggedRig.StartAsync(
                rig =>
                {
                    started = rig;
                    rig.Owners.Override = (server, request) =>
                        ReferenceEquals(server, rig.Owners.West) && request.Target == "/fhir/metadata" ? ScriptedResponse.Status(500) : rig.World.Answer(server, request);
                },
                CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30), Ct));

        failed.Message.ShouldContain("west");
        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    /// <summary>An arrangement that throws while the rig is built closes both owners the rig had already opened.</summary>
    [Fact]
    public async Task AnArrangementThatThrows_ClosesTheOwnersTheRigOpened()
    {
        LoopbackFhirServer[] opened = [];

        await Should.ThrowAsync<InvalidOperationException>(() => LoggedRig.StartAsync(
            null,
            CancellationToken.None,
            arrange: world =>
            {
                opened = [world.East.Server, world.West.Server];
                throw new InvalidOperationException("the arrangement failed");
            }));

        opened.Length.ShouldBe(2);
        opened.ShouldAllBe(server => server.IsDisposed);
    }

    /// <summary>A startup cancelled while it waits for the owners disposes what it started before the cancellation propagates.</summary>
    [Fact]
    public async Task ACancelledStartup_DisposesTheRig()
    {
        LoggedRig? started = null;
        using var cancel = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => LoggedRig.StartAsync(
                rig =>
                {
                    started = rig;
                    cancel.Cancel();
                },
                cancel.Token)
            .WaitAsync(TimeSpan.FromSeconds(30), Ct));

        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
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
    /// Each owner qualifies for the full view by explicitly declaring the typed or the untyped subject include, whatever the
    /// other declares and whatever wildcards sit beside it: token lists, <c>_include</c> and <c>_has</c> are certified, the
    /// published Observation includes are only the typed one, and a client's untyped include still does not plan.
    /// </summary>
    [Theory]
    [MemberData(nameof(QualifyingDeclarations))]
    public async Task QualifyingIncludeDeclarations_CertifyTheFullView_AndPublishOnlyTheTypedInclude(string[] east, string[] west)
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.ObservationIncludes = east;
            world.West.ObservationIncludes = west;
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(2, logs);
        PrototypeReferenceThreeOwnerTests.TokenListsAreCertified(admission.SearchCapabilities).ShouldBeTrue(logs);
        admission.SearchCapabilities.Resources.Single(r => r.Type == Observation).SearchIncludes.ShouldBe(["Observation:subject:Patient"]);
        var planner = new SearchPlanner(admission.SearchCapabilities, new ChainResolutionOptions(), new LimitOptions());
        planner.Plan(Observation, SearchQuery.Parse("_include=Observation:subject").Query!).Plan.ShouldBeNull("a client's untyped include stays refused");
        logs.ShouldNotContain("without token OR lists", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// An owner whose Observation includes declare neither the typed nor the untyped subject include exactly (wildcards only,
    /// nothing, another path, another target, or another case) is no candidate, whatever the other owner declares: the
    /// reference view is admitted, with token lists, <c>_include</c> and <c>_has</c> left out and the reason logged as
    /// information.
    /// </summary>
    [Theory]
    [MemberData(nameof(NonQualifyingDeclarations))]
    public async Task NonQualifyingIncludeDeclarations_KeepTheReferenceView_WithoutTokenLists(string[] east, string[] west)
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.ObservationIncludes = east;
            world.West.ObservationIncludes = west;
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(2, logs);
        PrototypeReferenceThreeOwnerTests.TokenListsAreCertified(admission.SearchCapabilities).ShouldBeFalse(logs);
        admission.SearchCapabilities.Resources.Single(r => r.Type == Observation).SearchIncludes.ShouldBeEmpty();
        (string Category, LogLevel Level, string Message) narrowed = rig.Logs.Entries.Where(e => e.Message.Contains("without token OR lists", StringComparison.Ordinal)).ShouldHaveSingleItem(logs);
        narrowed.Level.ShouldBe(LogLevel.Information);
        narrowed.Message.ShouldContain(
            "without token OR lists, _include or _has: not every shard declares the Observation:subject:Patient or Observation:subject include");
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    public static TheoryData<string[], string[]> QualifyingDeclarations => new()
    {
        { ["Observation:subject:Patient"], ["Observation:subject:Patient"] },
        { ["Observation:subject"], ["Observation:subject"] },
        { ["Observation:subject"], ["Observation:subject:Patient"] },
        { ["Observation:subject:Patient"], ["Observation:subject"] },
        // The pinned natives' own declarations: the untyped include beside a wildcard.
        { ["Observation:subject", "Observation:*"], ["*", "Observation:subject"] },
    };

    // A lower-case first letter in a type name is not evidence at all (the reader refuses the statement), so case is varied
    // where the reader accepts the value: the parameter, the whole source type and the whole target type.
    public static TheoryData<string[], string[]> NonQualifyingDeclarations => new()
    {
        { ["*", "Observation:*", "Observation:subject:*"], ["Observation:subject:Patient"] },
        { [], ["Observation:subject"] },
        { ["Observation:performer"], ["Observation:subject:Patient"] },
        { ["Observation:subject:Group"], ["Observation:subject"] },
        { ["Observation:Subject"], ["Observation:subject:Patient"] },
        { ["OBSERVATION:subject"], ["Observation:subject"] },
        { ["Observation:subject:PATIENT"], ["Observation:subject:Patient"] },
        { ["Observation:subject:Patient"], ["Observation:subject:*", "*"] },
        { ["Observation:subject"], [] },
    };

    /// <summary>
    /// Product-facing guard for the container oracle's <see cref="PinnedImageCapabilities.ProductAcceptsUntypedIncludeDeclaration"/>
    /// switch, kept apart from the oracle's fixture-derived expectations: complete token witnesses on scripted owners that
    /// declare only the untyped <c>Observation:subject</c> include, as both pinned images do, run through the real catalog.
    /// Token lists are certified exactly when the switch says the product accepts the untyped declaration, so a product that
    /// changes its rule while the switch stays put fails here. The typed declaration is the control: the same witnesses
    /// certify, so the untyped outcome is not vacuous.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TokenListCertification_UnderUntypedOnlyIncludeDeclarations_MatchesTheOracleSwitch(bool untypedOnly)
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            string[] declaration = untypedOnly ? ["Observation:subject"] : ["Observation:subject:Patient"];
            world.East.ObservationIncludes = declaration;
            world.West.ObservationIncludes = declaration;
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        PrototypeReferenceThreeOwnerTests.TokenListsAreCertified(admission.ShouldNotBeNull(logs).SearchCapabilities)
            .ShouldBe(!untypedOnly || PinnedImageCapabilities.ProductAcceptsUntypedIncludeDeclaration, logs);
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
    /// Both owners hold the shared Patient, but east holds no other. The forward chain's witness needs a further Patient, so
    /// no witness set could exist; but the catalog's Patient replay probe, which runs for every owner before any reference
    /// certification, needs two Patients to redeem a cursor and refuses first. No Observation is ever requested, so no
    /// Observation failure can decide this host, and no reference outcome is logged.
    /// </summary>
    [Fact]
    public async Task AnOwnerWithOnlyTheSharedPatient_IsRefusedByThePatientProbes_BeforeAnyObservationIo()
    {
        await using var rig = await LoggedRig.StartAsync(world => world.East.Patients.RemoveAll(p => p.Id != ReferenceWitnessWorld.SharedId));

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Owners.East.Requests.Concat(rig.Owners.West.Requests).ShouldAllBe(r => !r.Target.Contains("Observation", StringComparison.Ordinal), logs);
        rig.Owners.East.Requests.ShouldContain(r => r.Target.Contains("_sort=_lastUpdated", StringComparison.Ordinal), "the Patient replay probe ran");
        rig.Logs.Entries.ShouldNotContain(e => e.Message.Contains("reference", StringComparison.OrdinalIgnoreCase), logs);
    }
    /// <summary>
    /// East's replay probe sees two Patients, so the Patient view is admissible, but its Patient inventory, read later and to
    /// its end, holds only the shared one. The forward chain's witness needs a further Patient, so the witness set is proven
    /// absent from the Patient inventories alone, before any Observation is read: the Patient view, logged as information.
    /// </summary>
    [Fact]
    public async Task ACompletedInventoryWithOnlyTheSharedPatient_SettlesThePatientView_BeforeAnyObservationIo()
    {
        await using var rig = await LoggedRig.StartAsync(world => world.East.UnsortedPatientSearchShowsOnlyTheSharedPatient = true);

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("no witnesses (complete inventory); shard east (k7q2) has no complete witness set against shard west (p5w8); missing other-patient", customMessage: logs);
        rig.Owners.East.Requests.Concat(rig.Owners.West.Requests)
            .ShouldAllBe(r => !r.Target.Contains("Observation", StringComparison.Ordinal), logs);
    }
    /// <summary>
    /// East lacks its relative witness, so the run would keep the Patient view; but one of east's Patients carries a later
    /// name entry whose family, or given name, is an undecodable string. Every string an inventory row's names and codings
    /// hold is decoded as the row arrives, though only the first family is kept, so the row breaks the shard's contract:
    /// the host stays cold, never a Patient view over a row it could not read. An undecodable coding on an Observation is
    /// the same.
    /// </summary>
    [Theory]
    [InlineData("""{"family":"\uD800"}""")]
    [InlineData("""{"family":"Ok","given":["\uD800"]}""")]
    [InlineData("coding")]
    public async Task AnUndecodableLaterNameOrCoding_IsAContractFailure_NotThePatientView(string raw)
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.Observations.RemoveAll(o => o.Id == "e-rel");
            if (raw == "coding")
            {
                world.East.AddObservation("e-bad", null, "c-bad");
                world.East.Observations[^1] = world.East.Observations[^1] with { RawLaterCoding = """{"code":"\uD800"}""" };
            }
            else
            {
                int at = world.East.Patients.FindIndex(p => p.Id == "ep2");
                world.East.Patients[at] = world.East.Patients[at] with { RawLaterName = raw };
            }
        });

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe Inventory failed on shard east (k7q2)");
        logs.ShouldNotContain("without Observation reference paths", customMessage: logs);
    }
    /// <summary>
    /// Every drawn list and pair lookup is fully controlled, but east also holds a third Orchid, whose id no owner stores under
    /// every base. The ordinary and id-only name searches agree on the three Orchids, a list that would have no excluded
    /// same-id row for the third, so the witness set is incomplete: the Patient view, logged as information, and no
    /// rewritten request naming it is sent.
    /// </summary>
    [Fact]
    public async Task AChainNameMatchingAnUncontrolledPatient_KeepsThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync(world => world.East.AddPatient("orchid-3", ReferenceWitnessWorld.SharedFamily, "Ola"));

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("no witnesses (complete inventory); shard east (k7q2) has no complete witness set against shard west (p5w8); missing forward-chain-same-id-control", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
        rig.Owners.East.Requests.Concat(rig.Owners.West.Requests)
            .ShouldAllBe(r => !r.Target.StartsWith("/fhir/Observation", StringComparison.Ordinal) || !r.Target.Contains("orchid-3", StringComparison.Ordinal), logs);
    }

    /// <summary>
    /// East's name search, ordinary and id-only alike, also returns ep2, whose id is stored only under east's base. Its family
    /// is Orc, which the probe name Orchid starts with, so an engine may well match it: it is no Patient the search must leave
    /// out, and the two searches agree, so the live key set decides. It would send a list without every excluded same-id row,
    /// so the witness set is incomplete and the Patient view is kept, with no rewritten request naming ep2.
    /// </summary>
    [Fact]
    public async Task AChainNameSearchReturningAnUncontrolledPatient_KeepsThePatientView_WithoutAnyPrimary()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.Patients[1] = world.East.Patients[1] with { Family = "Orc" };
            world.East.NameSearchAlsoReturns = "ep2";
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("no witnesses (complete inventory); shard east (k7q2) has no complete witness set against shard west (p5w8); missing forward-chain-same-id-control", customMessage: logs);
        rig.Owners.East.Requests.Concat(rig.Owners.West.Requests)
            .ShouldAllBe(r => !r.Target.StartsWith("/fhir/Observation", StringComparison.Ordinal) || !r.Target.Contains("ep2", StringComparison.Ordinal), logs);
    }

    /// <summary>
    /// East's third Orchid has its excluded control on every owner, a reference to west's orchid-3, but no owner stores a
    /// reference to east's orchid-3 itself: the forward chain's list would have an arm with no positive row, which a backend
    /// dropping that arm would pass. The witness set is incomplete: the Patient view, with no rewritten request naming it.
    /// </summary>
    [Fact]
    public async Task AChainListArmWithoutAPositiveRow_KeepsThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.AddPatient("orchid-3", ReferenceWitnessWorld.SharedFamily, "Ola");
            world.East.AddObservation("e-w-o3", world.West.BaseUrl + "/Patient/orchid-3", "c-e-w-o3");
            world.West.AddObservation("w-own-o3", world.West.BaseUrl + "/Patient/orchid-3", "c-w-own-o3");
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("missing forward-chain-same-id-control", customMessage: logs);
        rig.Owners.East.Requests.Concat(rig.Owners.West.Requests)
            .ShouldAllBe(r => !r.Target.StartsWith("/fhir/Observation", StringComparison.Ordinal) || !r.Target.Contains("orchid-3", StringComparison.Ordinal), logs);
    }
    /// <summary>
    /// East stores west's x2 only in a versioned absolute spelling. The classifier reads it as west's x2, so x2 is still
    /// stored under every base, but no served lookup for west's x2 emits or excludes that spelling: west's x2 can be neither an
    /// arm nor an excluded control on east, so no list naming x2 is drawn there. East then has only two ids stored in every
    /// spelling class under every base, too few for a list of three: the witness set is incomplete, the Patient view.
    /// </summary>
    [Fact]
    public async Task ADrawnArmWhoseOnlyPositiveIsVersioned_KeepsThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            int at = world.East.Observations.FindIndex(o => o.Id == "e-fx2");
            world.East.Observations[at] = world.East.Observations[at] with { Subject = world.West.BaseUrl + "/Patient/x2/_history/1" };
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("no witnesses (complete inventory); shard east (k7q2) has no complete witness set against shard west (p5w8); missing reference-list own,own,own", customMessage: logs);
    }

    /// <summary>
    /// East's third Orchid is stored under every base on both owners, but west stores east's orchid-3 only in a versioned
    /// absolute spelling. The forward chain's agreed key set names east's orchid-3, which has no exact positive on west: the
    /// witness set is incomplete, so the Patient view; no primary is sent, so no backend verdict decides it.
    /// </summary>
    [Fact]
    public async Task AForwardChainArmWhoseOnlyPositiveIsVersioned_KeepsThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.AddPatient("orchid-3", ReferenceWitnessWorld.SharedFamily, "Ola");
            world.East.AddObservation("e-o3", "Patient/orchid-3", "c-e-o3");
            world.East.AddObservation("e-w-o3", world.West.BaseUrl + "/Patient/orchid-3", "c-e-w-o3");
            world.West.AddObservation("w-own-o3", world.West.BaseUrl + "/Patient/orchid-3", "c-w-own-o3");
            world.West.AddObservation("w-e-o3", world.East.BaseUrl + "/Patient/orchid-3/_history/1", "c-w-e-o3");
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("missing forward-chain-same-id-control", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }
    /// <summary>
    /// East's third Orchid leaves the forward chain's name list uncontrolled, which alone keeps the Patient view; but west also
    /// drops the third arm of every list of three, which the reference-list matrix, verified after the forward chain, shows.
    /// The uncontrolled list is recorded and only its primaries skipped; every other probe still runs, and any failure wins:
    /// the host stays cold naming the later probe.
    /// </summary>
    [Fact]
    public async Task AnUncontrolledChainList_DoesNotHideALaterProbeFailure()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.AddPatient("orchid-3", ReferenceWitnessWorld.SharedFamily, "Ola");
            world.West.DropsThirdReferenceArm = true;
        });

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe ReferenceLookup failed on shard west (p5w8)");
        logs.ShouldNotContain("without Observation reference paths", customMessage: logs);
    }
    /// <summary>
    /// East's id-only name search returns one Patient more than its ordinary name search, within the bound. The two searches
    /// disagree, which is a failed probe of a complete witness set, not an incomplete one: the host stays cold.
    /// </summary>
    [Fact]
    public async Task AnIdOnlyNameSearchDisagreeingWithTheOrdinaryOne_LeavesTheHostCold()
    {
        await using var rig = await LoggedRig.StartAsync(world => world.East.ProjectedPatientSearchAddsAPatient = true);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe ForwardChain failed on shard east (k7q2) against shard west (p5w8)");
    }

    /// <summary>
    /// Every Patient on both owners has the shared family name, so the inventory holds no Patient a correct search for it
    /// must leave out: a backend answering it correctly returns every Patient, which proves nothing about its filter. That is
    /// missing evidence, not a failed probe: only the forward-chain probe is skipped, every other probe passes, and the
    /// Patient view is kept with information naming the missing discriminating name. A family of a lone combining mark folds
    /// to no letter at all, so it discriminates nothing, even against Patients whose other names are letters.
    /// </summary>
    [Theory]
    [InlineData(ReferenceWitnessWorld.SharedFamily)]
    [InlineData("\u0301")]
    public async Task EveryPatientSharingTheProbeName_KeepsThePatientView(string family)
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            foreach (WitnessOwner owner in new[] { world.East, world.West })
            {
                for (int i = 0; i < owner.Patients.Count; i++)
                {
                    owner.Patients[i] = owner.Patients[i] with { Family = family };
                }
            }
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("no witnesses (complete inventory); shard east (k7q2) has no complete witness set against shard west (p5w8); missing forward-chain-discriminating-name", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// The shared family name is written in Deseret capitals, and east also holds a Patient whose every name is the same
    /// letters in Deseret small letters, a case pair outside the Basic Multilingual Plane. A correct engine matches it case-
    /// insensitively, so it is no Patient the search must leave out: never a control, never cold. Either way the Patient view,
    /// with the diagnostic depending on the runtime: with Unicode collation and normalization support, the Deseret name still
    /// discriminates (east's Birch and Cedar are controls), but the id of the Patient it also finds is not stored under every
    /// base, so the chain's list is incomplete; without it (invariant globalization), a non-ASCII name discriminates nothing.
    /// </summary>
    [Fact]
    public async Task ASupplementaryPlaneCaseVariantOfTheProbeName_IsNoControl()
    {
        const string Capitals = "\U00010400\U00010401\U00010402";
        const string Smalls = "\U00010428\U00010429\U0001042A";
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.Patients[0] = world.East.Patients[0] with { Family = Capitals };
            world.West.Patients[0] = world.West.Patients[0] with { Family = Capitals };
            world.East.AddPatient("ds", Smalls, Smalls);
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain(CollationAvailable ? "missing forward-chain-same-id-control" : "missing forward-chain-discriminating-name", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// The shared family name and another east Patient's family each hold 20,000 distinct words, every one unrelated to every
    /// other: within the byte budget, but quadratic in words to compare. Past the length ceiling, neither discriminates, so
    /// the classifier decides without reading a word, no name search sends the shared name, and no owner has a control: the
    /// Patient view, promptly.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task HugeNames_KeepThePatientView_Promptly()
    {
        string shared = string.Join(' ', Enumerable.Range(0, 20_000).Select(i => $"Q{i:x4}"));
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.Patients[0] = world.East.Patients[0] with { Family = shared };
            world.West.Patients[0] = world.West.Patients[0] with { Family = shared };
            world.East.AddPatient("big", string.Join(' ', Enumerable.Range(0, 20_000).Select(i => $"B{i:x4}")), "Tam");
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("no witnesses (complete inventory); shard east (k7q2) has no complete witness set against shard west (p5w8); missing forward-chain-discriminating-name", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// Compatibility decomposition turns ™ into the letters TM, so a name holding Birch™Orchid tokenized only after it is one
    /// word, BIRCHTMORCHID, while a whole-word engine sees Birch and Orchid. In each direction that engine returns the other
    /// spelling's Patient (scripted as the extra name-search result): it is never a control, never cold. With Orchid probed,
    /// the candidate's id is not stored under every base, so the chain's list is incomplete; with Birch™Orchid probed the
    /// same holds, unless the runtime lacks collation and normalization support, where a non-ASCII name discriminates nothing.
    /// Either way, the Patient view.
    /// </summary>
    [Theory]
    [InlineData(ReferenceWitnessWorld.SharedFamily, "Birch\u2122Orchid", true)]
    [InlineData("Birch\u2122Orchid", ReferenceWitnessWorld.SharedFamily, false)]
    public async Task ACompatibilityDecompositionThatJoinsWords_IsNoControl(string shared, string candidate, bool asciiProbe)
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.Patients[0] = world.East.Patients[0] with { Family = shared };
            world.West.Patients[0] = world.West.Patients[0] with { Family = shared };
            world.East.AddPatient("tm", candidate, "Tam");
            world.East.NameSearchAlsoReturns = "tm";
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain(asciiProbe || CollationAvailable ? "missing forward-chain-same-id-control" : "missing forward-chain-discriminating-name", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// A full case fold expands ß to ss, which no rune-by-rune fold reproduces. In each direction a correct engine may return
    /// the other spelling's Patient (scripted here as the extra name-search result): it is never a control, never cold. With ß
    /// in the probe name, the name discriminates nothing; with ß only in the candidate, the candidate is no control, and its
    /// id is not stored under every base, so the chain's list is incomplete. Either way, the Patient view. The diagnostics do
    /// not depend on the runtime's collation support: ß is never discriminating, and STRASSE is ASCII.
    /// </summary>
    [Theory]
    [InlineData("Straße", "STRASSE", "missing forward-chain-discriminating-name")]
    [InlineData("STRASSE", "Straße", "missing forward-chain-same-id-control")]
    public async Task AnExpandingCaseFoldOfTheProbeName_IsNoControl(string shared, string candidate, string missing)
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.Patients[0] = world.East.Patients[0] with { Family = shared };
            world.West.Patients[0] = world.West.Patients[0] with { Family = shared };
            world.East.AddPatient("st", candidate, candidate);
            world.East.NameSearchAlsoReturns = "st";
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain(missing, customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// Every east Patient has the shared family name; only west holds Patients clearly unrelated to it. East ignores the name
    /// filter, which its answers cannot show, since every east Patient may match; west excludes its controls, and the ordinary
    /// and id-only searches agree (over the bound). Discrimination is per owner: east has no control for any selected name, so
    /// the witness set is incomplete and the Patient view is kept, never certified.
    /// </summary>
    [Fact]
    public async Task AnOwnerWithoutItsOwnNameControl_KeepsThePatientView()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            for (int i = 0; i < world.East.Patients.Count; i++)
            {
                world.East.Patients[i] = world.East.Patients[i] with { Family = ReferenceWitnessWorld.SharedFamily };
            }

            world.East.NameSearchIgnoresTheFilter = true;
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(1, logs);
        logs.ShouldContain("no witnesses (complete inventory); shard east (k7q2) has no complete witness set against shard west (p5w8); missing forward-chain-discriminating-name", customMessage: logs);
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logs);
    }

    /// <summary>
    /// The variant of <see cref="AnOwnerWithoutItsOwnNameControl_KeepsThePatientView"/> where east does hold a control: ep3 is
    /// a Birch, clearly unrelated to Orchid, and east, ignoring the name filter, returns it. A returned control is a failed
    /// probe: the host stays cold.
    /// </summary>
    [Fact]
    public async Task AnOwnerReturningItsOwnNameControl_LeavesTheHostCold()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.Patients[1] = world.East.Patients[1] with { Family = ReferenceWitnessWorld.SharedFamily };
            world.East.NameSearchIgnoresTheFilter = true;
        });

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe ForwardChain failed on shard east (k7q2) against shard west (p5w8)");
    }

    /// <summary>
    /// Each owner's control comes from the other owner's probe name: every east Patient is an Orchid and every west Patient a
    /// Willow, the shared Patient included, so the Orchid probe discriminates only on west and the Willow probe only on east.
    /// Across the selected name probes every owner has a control it must leave out, and leaves it out: certified.
    /// </summary>
    [Fact]
    public async Task NameControlsFromEitherProbe_CoverEveryOwner()
    {
        await using var rig = await LoggedRig.StartAsync(world =>
        {
            world.East.AddPatient("ep6", ReferenceWitnessWorld.SharedFamily, "Gil");
            world.West.AddPatient("wp6", "Willow", "Hal");
            for (int i = 0; i < world.East.Patients.Count; i++)
            {
                world.East.Patients[i] = world.East.Patients[i] with { Family = ReferenceWitnessWorld.SharedFamily };
                world.West.Patients[i] = world.West.Patients[i] with { Family = "Willow" };
            }
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct);

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        admission.ShouldNotBeNull(logs).ReadableResourceTypes.Length.ShouldBe(2, logs);
    }
    /// name search also returns Birch and Cedar, whose every name part is clearly unrelated to the probe name Orchid. The
    /// inventory holds such Patients, so the evidence is complete and the probe failed: the host stays cold.
    /// </summary>
    [Fact]
    public async Task ANameSearchIgnoringItsFilter_LeavesTheHostCold()
    {
        await using var rig = await LoggedRig.StartAsync(world => world.East.NameSearchIgnoresTheFilter = true);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe ForwardChain failed on shard east (k7q2) against shard west (p5w8)");
    }

    /// <summary>
    /// West's Patient inventory runs into the byte budget: nothing read proves the witnesses absent, so the Patient view is kept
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
    /// stage, not by the bound at the primary stage, so nothing is proven: the host stays cold. The family is within the name
    /// length ceiling, so it discriminates; its percent signs, each sent as %25, make the lookup long enough that every other
    /// request the run sends still fits the limit.
    /// </summary>
    [Fact]
    public async Task AWitnessRequestThatDoesNotFit_IsNotTakenForTheBoundsRefusal()
    {
        string family = "L" + new string('%', 127);
        int limit = $"/fhir/Patient?name={Uri.EscapeDataString(family)}&_count=1".Length + 4;
        await using var rig = await LoggedRig.StartAsync(
            world =>
            {
                world.East.Patients[0] = world.East.Patients[0] with { Family = family };
                world.West.Patients[0] = world.West.Patients[0] with { Family = family };
                world.East.AddPatient("long-1", family, "Lu");
                world.East.AddPatient("long-2", family, "Lo");
            },
            new Dictionary<string, ShardRequestLimits> { ["east"] = new(limit, 8192), ["west"] = new(limit, 8192) });
        var answered = new System.Collections.Concurrent.ConcurrentQueue<(string Target, int? Status)>();
        Func<Shards.UnitTests.Http.LoopbackFhirServer, Shards.UnitTests.Http.RecordedRequest, Shards.UnitTests.Http.ScriptedResponse?> answer = rig.Owners.Override!;
        rig.Owners.Override = (server, request) =>
        {
            Shards.UnitTests.Http.ScriptedResponse? response = answer(server, request);
            answered.Enqueue((request.Target, response?.StatusCode));
            return response;
        };

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, Ct)).ShouldBeNull();

        string logs = string.Join(Environment.NewLine, rig.Logs.Entries.Select(e => e.Message));
        rig.Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(logs)
            .Message.ShouldContain("probe ForwardChain failed on shard east (k7q2) against shard west (p5w8)");

        // The ordinary name lookup reached both owners and was answered, every page of it; nothing but its continuation pages
        // followed on either owner, so the chain's id-only witness request was refused before it was sent, and no rewritten
        // primary followed.
        string lookup = $"/fhir/Patient?name={Uri.EscapeDataString(family)}&_count=1";
        foreach (Shards.UnitTests.Http.LoopbackFhirServer owner in new[] { rig.Owners.East, rig.Owners.West })
        {
            string[] targets = [.. owner.Requests.Select(r => r.Target)];
            int sent = Array.IndexOf(targets, lookup);
            sent.ShouldBeGreaterThanOrEqualTo(0, logs);
            string[] after = targets[(sent + 1)..];
            after.ShouldAllBe(target => target.StartsWith("/fhir/Patient?ct=", StringComparison.Ordinal), logs);
            answered.Where(a => a.Target == lookup || after.Contains(a.Target)).ShouldAllBe(a => a.Status == 200, logs);
        }

        answered.Count(a => a.Target == lookup).ShouldBe(2, logs);
        rig.Owners.East.Requests.Concat(rig.Owners.West.Requests).ShouldAllBe(
            r => !r.Target.Contains("_elements", StringComparison.Ordinal)
                && !(r.Target.StartsWith("/fhir/Observation", StringComparison.Ordinal) && r.Target.Contains("long-", StringComparison.Ordinal)),
            logs);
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

    // The certification's own probe of the runtime's Unicode collation and normalization support (ReferenceRow, internal to
    // the Shards assembly): read rather than re-derived, so a regression's expected diagnostic follows the real classifier.
    private static bool CollationAvailable { get; } = (bool)(typeof(PrototypeBackendCatalog).Assembly
        .GetType("Ignixa.Federation.Shards.Capabilities.Refresh.ReferenceRow", throwOnError: true)!
        .GetProperty("CollationAvailable", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
        .GetValue(null)!);

    private sealed class LoggedRig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly ServiceProvider _services;
        private readonly SendCounter _meter = new();
        private Task? _run;
        private DateTimeOffset _started;

        private LoggedRig(Action<ReferenceWitnessWorld>? arrange, IReadOnlyDictionary<string, ShardRequestLimits>? limits, bool westFirst)
        {
            try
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
            }
            catch (Exception setup)
            {
                // No caller holds a rig whose constructor threw, so it releases what it had acquired.
                RigStart.ReleaseAfterFailedSetup(setup, _services, Router, Logs, Owners, _stop);
                throw;
            }
        }

        public PrototypeOwners Owners { get; } = new();

        public SyntheticCredentials Credentials { get; } = new();

        public ReferenceWitnessWorld World { get; }

        public ManualTimeProvider Clock { get; } = new();

        public CapturedLogs Logs { get; } = new();

        public MultiShardHttpClient Router { get; }

        public ShardCapabilityRefresher Refresher { get; }

        public IReadOnlyDictionary<string, int> RouterSends => _meter.Sends.ToDictionary(p => p.Key.Value, p => p.Value);

        /// <summary>Gets whether <see cref="DisposeAsync"/> has completed: the refresh loop stopped and every owner closed.</summary>
        public bool IsDisposed { get; private set; }

        /// <summary>Gets the refresh loop, once started.</summary>
        public Task? Run => _run;

        public static Task<LoggedRig> StartAsync(
            Action<ReferenceWitnessWorld>? arrange = null, IReadOnlyDictionary<string, ShardRequestLimits>? limits = null, bool westFirst = false) =>
            StartAsync(null, CancellationToken.None, arrange, limits, westFirst);

        /// <summary>
        /// Starts the rig and returns it once both owners' first fetch published evidence. <paramref name="created"/> sees the rig
        /// before its refresh loop starts.
        /// </summary>
        public static async Task<LoggedRig> StartAsync(
            Action<LoggedRig>? created,
            CancellationToken cancellationToken,
            Action<ReferenceWitnessWorld>? arrange = null,
            IReadOnlyDictionary<string, ShardRequestLimits>? limits = null,
            bool westFirst = false)
        {
            var rig = new LoggedRig(arrange, limits, westFirst);
            try
            {
                created?.Invoke(rig);
                rig._started = rig.Clock.GetUtcNow();
                rig._run = rig.Refresher.RunAsync(rig._stop.Token);
                await AdapterRig.UntilAsync(() => RigStart.Published(rig.Refresher, rig._run, failuresCount: false), cancellationToken);
                return rig;
            }
            catch (Exception startup)
            {
                // The caller gets the rig only from a start that succeeded, so a failed start gives back what it started.
                await RigStart.DisposeAfterFailedStartAsync(rig, startup);
                throw;
            }
        }

        public async Task RefreshAsync()
        {
            ShardCapabilitySnapshot before = Refresher.Current;
            Clock.Advance(AdapterRig.UntilTheNextSweep(Clock, _started));
            await AdapterRig.UntilAsync(() => Refresher.Current.Shards.All(e => !ReferenceEquals(e.Value, before.Shards[e.Key])), TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync();
                if (_run is not null)
                {
                    await _run.WaitAsync(AdapterRig.Patience);
                }
            }
            finally
            {
                _stop.Dispose();
                await _services.DisposeAsync();
                Router.Dispose();
                Logs.Dispose();
                await Owners.DisposeAsync();
                IsDisposed = true;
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
