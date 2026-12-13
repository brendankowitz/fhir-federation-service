using System.Net;
using System.Text.Json;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Tests.Integration.Adapters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The stock prototype catalog admits the Observation.subject:Patient reference paths (<c>_include</c>, <c>_revinclude</c>,
/// the distributed forward chain and the distributed <c>_has</c>) only when live witnesses on every owner prove the own-base
/// absolute lookup form is local-only. Without witness candidates it admits exactly the Patient view and refuses the
/// reference searches with <c>400 not-supported</c> before any owner I/O; with witnesses that fail a probe the host stays cold.
/// </summary>
public sealed class PrototypeCatalogReferencePathTests
{
    private static readonly string[] EastObservations = ["e-rel", "e-own", "e-for", "e-ctl", "e-own3", "e-for2", "e-for3", "e-x2", "e-fx2", "e-x3", "e-fx3"];
    private static readonly string[] WestObservations = ["w-rel", "w-own", "w-for", "w-ctl", "w-own3", "w-for2", "w-for3", "w-x2", "w-fx2", "w-x3", "w-fx3"];

    private static readonly string[] ReferencePathSearchTargets =
    [
        "/Observation?_include=Observation:subject:Patient",
        "/Patient?_revinclude=Observation:subject",
        "/Observation?subject:Patient.name=Orchid",
        "/Patient?_has:Observation:subject:code=oracle-code",
    ];

    public static TheoryData<string> ReferencePathSearches => [.. ReferencePathSearchTargets];

    /// <summary>Counts and totals stay uncertified on the admitted host: no exact-count shape is proven.</summary>
    public static TheoryData<string> CountSearches => new()
    {
        "/Patient?_count=0",
        "/Patient?_summary=count",
        "/Observation?_count=0",
        "/Observation?code=c-e-rel&_summary=count",
        "/Patient?name=Orchid&_total=accurate",
        "/Observation?code=c-e-rel&_total=estimate",
        "/Observation?subject:Patient.name=Bo&_total=accurate",
        "/Patient?_has:Observation:subject:code=c-e-for&_count=0",
    };

    /// <summary>What the reference certification does not widen.</summary>
    public static TheoryData<string> UnrelatedRefusals => new()
    {
        "/Patient?_include=Patient:organization",
        "/Patient?family=Orchid",
        "/Patient?_sort=_lastUpdated",
        "/Observation?status=final",
        "/Observation?subject=Patient/shared",
        "/Observation?subject:Patient.name=Orchid,Bo",
    };

    /// <summary>Each broken witness behavior, the probe that refuses it, and the owners the refusal names.</summary>
    public static TheoryData<string, string, string, string> Mutations
    {
        get
        {
            var data = new TheoryData<string, string, string, string>();
            foreach ((string mutation, string probe, string owner, string other) in ReferenceWitnessWorld.Mutations)
            {
                data.Add(mutation, probe, owner, other);
            }

            return data;
        }
    }

    /// <summary>The reduced pinned captures advertise no Observation reference search: no candidates, today's Patient view.</summary>
    [Theory]
    [MemberData(nameof(ReferencePathSearches))]
    public async Task ReferencePathSearch_WithoutAReferenceAdvertisement_IsRefusedBeforeOwnerIo(string search)
    {
        await using var rig = new CatalogBackendRig();
        using SearchHost host = rig.Start();
        await host.WaitForReadinessAsync();

        await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, search);
    }

    /// <summary>
    /// Owners advertise the reference search and hold Observations, but no Patient id is held by both: there is no witness
    /// candidate, so the host admits exactly the Patient view, the name walkthrough still works and the reference searches stay refused.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReferencePathSearches))]
    public async Task ReferencePathSearch_WithoutACollidingPatient_IsRefused_AndThePatientViewIsAdmitted(string search)
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.West.Patients.RemoveAll(p => p.Id == ReferenceWitnessWorld.SharedId);
        using SearchHost host = await StartAdmittedAsync(rig);

        await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, search);
        await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, "/Observation?_id=e-rel");
        SearchResult name = await host.GetAsync("/Patient?name=Orchid", host.Token());
        name.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadAllAsync(host, "/Patient?name=Orchid")).Select(e => e.FullUrl).ShouldBe([rig.Owners.East.BaseUrl + "/Patient/shared"]);
    }

    /// <summary>
    /// The native collision seeds' shape: both owners hold <c>Patient/dup</c>, east stores only a relative reference to it and
    /// west a relative and an absolute one to east's. The witness set is incomplete, so there is no candidate: the host admits
    /// exactly the Patient view, logs which witness is missing, and the walkthrough pages while reference searches stay refused.
    /// </summary>
    [Fact]
    public async Task ACollisionSeedShapedTenant_AdmitsThePatientView_AndLogsTheMissingWitness()
    {
        await using var rig = new CatalogBackendRig();
        var world = new ReferenceWitnessWorld(rig.Owners.East, rig.Owners.West);
        world.East.AddPatient("dup", ReferenceWitnessWorld.SharedFamily, "Ana");
        world.West.AddPatient("dup", ReferenceWitnessWorld.SharedFamily, "Bo");
        world.East.AddPatient("e2", "Birch", "Cy");
        world.West.AddPatient("w2", "Dune", "Ed");
        world.East.AddObservation("obs-dup", "Patient/dup", "c-dup");
        world.West.AddObservation("obs-dup", "Patient/dup", "c-dup");
        world.West.AddObservation("obs-xref", rig.Owners.East.BaseUrl + "/Patient/dup", "c-xref");
        rig.Owners.Override = world.Answer;
        using var logs = new CapturedLogs();
        using SearchHost host = await StartAdmittedAsync(rig, logs);

        (string Category, LogLevel Level, string Message) fallback = await logs.WaitForAsync(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));

        fallback.Level.ShouldBe(LogLevel.Information);
        fallback.Message.ShouldContain("shard east (k7q2) has no complete witness set against shard west (p5w8); missing patient-alternatives");
        fallback.Message.ShouldNotContain("dup");
        logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning && e.Category.Contains("PrototypeBackendCatalog", StringComparison.Ordinal));
        SearchResult first = await host.GetAsync("/Patient?name=Orchid&_count=1", host.Token());
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        first.Entries.ShouldHaveSingleItem();
        first.Link("next").ShouldNotBeNull();
        (await ReadAllAsync(host, "/Patient?name=Orchid&_count=1")).Select(e => e.FullUrl).ShouldBe(
            [rig.Owners.East.BaseUrl + "/Patient/dup", rig.Owners.West.BaseUrl + "/Patient/dup"], ignoreOrder: true);
        foreach (string search in ReferencePathSearchTargets)
        {
            await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, search);
        }
    }

    /// <summary>A witness set missing one spelling is not a failed probe: the Patient view is admitted, not a cold host.</summary>
    [Fact]
    public async Task AMissingWitness_FallsBackToThePatientView_NotAColdHost()
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.East.Observations.RemoveAll(o => o.Id == "e-rel");
        using var logs = new CapturedLogs();
        using SearchHost host = await StartAdmittedAsync(rig, logs);

        (string Category, LogLevel Level, string Message) fallback = await logs.WaitForAsync(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));

        fallback.Level.ShouldBe(LogLevel.Information);
        fallback.Message.ShouldContain("shard east (k7q2) has no complete witness set against shard west (p5w8); missing relative");
        (await host.GetAsync("/Patient?name=Orchid", host.Token())).StatusCode.ShouldBe(HttpStatusCode.OK);
        foreach (string search in ReferencePathSearchTargets)
        {
            await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, search);
        }
    }

    /// <summary>
    /// One owner already rules the shared id out with a missing spelling, so the other owner's oversized coding index is never
    /// built: the Patient view, in either evaluation order, and no budget refusal.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOwnerWithoutTheRelativeWitness_KeepsThePatientView_ThoughTheOtherOverflowsTheCodingBudget(bool eastLacksTheRelativeWitness)
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        (WitnessOwner lacking, WitnessOwner overflowing) = eastLacksTheRelativeWitness ? (world.East, world.West) : (world.West, world.East);
        lacking.Observations.RemoveAll(o => o.Id.EndsWith("-rel", StringComparison.Ordinal));
        overflowing.AddObservation($"{overflowing.Name}-many", null, [.. Enumerable.Range(0, 300).Select(i => $"c-many-{i}")]);
        using var logs = new CapturedLogs();
        using SearchHost host = await StartAdmittedAsync(rig, logs);

        (string Category, LogLevel Level, string Message) fallback = await logs.WaitForAsync(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));

        fallback.Level.ShouldBe(LogLevel.Information);
        fallback.Message.ShouldContain($"shard {lacking.Name} ({Alias(lacking.Name)}) has no complete witness set against shard {overflowing.Name} ({Alias(overflowing.Name)}); missing relative");
        logs.Entries.ShouldNotContain(e => e.Message.Contains("admission refused", StringComparison.Ordinal));
        await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, ReferencePathSearchTargets[0]);
    }

    /// <summary>
    /// An owner whose inventory has no qualifying code pair proves the witness set absent, whatever the other owner's coding
    /// index would cost: the Patient view in either evaluation order, never a budget refusal.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOwnerWithOneRepeatedCode_KeepsThePatientView_ThoughTheOtherOverflowsTheCodingBudget(bool eastHasOneCode)
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        (WitnessOwner single, WitnessOwner overflowing) = eastHasOneCode ? (world.East, world.West) : (world.West, world.East);
        for (int i = 0; i < single.Observations.Count; i++)
        {
            single.Observations[i] = single.Observations[i] with { Codes = ["c-same"] };
        }

        overflowing.AddObservation($"{overflowing.Name}-many", null, [.. Enumerable.Range(0, 300).Select(i => $"c-many-{i}")]);
        using var logs = new CapturedLogs();
        using SearchHost host = await StartAdmittedAsync(rig, logs);

        (string Category, LogLevel Level, string Message) fallback = await logs.WaitForAsync(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));

        fallback.Level.ShouldBe(LogLevel.Information);
        fallback.Message.ShouldContain($"shard {single.Name} ({Alias(single.Name)}) has no complete witness set against shard {overflowing.Name} ({Alias(overflowing.Name)}); missing distinct-codes");
        logs.Entries.ShouldNotContain(e => e.Message.Contains("admission refused", StringComparison.Ordinal));
    }

    /// <summary>
    /// A contract failure recurs on every attempt: the cursor repeating at the row limit refuses each attempt's own inventory,
    /// and never reads as a truncation that would fall back to the Patient view.
    /// </summary>
    [Fact]
    public async Task ACursorRepeatingAtTheRowLimit_RefusesEveryAttempt()
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.Break("Observation inventory cursor repeats at the row limit");
        using var logs = new CapturedLogs();
        using SearchHost host = rig.Start(setup => setup.ConfigureServices = services => services.AddSingleton<ILoggerProvider>(logs));

        await logs.WaitForAsync(_ => logs.Entries.Count(e => e.Message.Contains("admission refused", StringComparison.Ordinal)) >= 2);

        logs.Entries.Where(e => e.Message.Contains("admission refused", StringComparison.Ordinal)).Take(2)
            .ShouldAllBe(e => e.Message.Contains("probe Inventory failed on shard west (p5w8)", StringComparison.Ordinal));
        logs.Entries.ShouldNotContain(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));
        await ShouldStayColdAsync(host);
    }

    [Fact]
    public async Task Include_FetchesEachSubjectFromTheOwnerItsStoredSpellingNames()
    {
        await using var rig = new CatalogBackendRig();
        Witnesses(rig);
        using SearchHost host = await StartAdmittedAsync(rig);
        string east = rig.Owners.East.BaseUrl;
        string west = rig.Owners.West.BaseUrl;

        IReadOnlyList<(string FullUrl, string Mode)> entries = await ReadAllAsync(host, "/Observation?_include=Observation:subject:Patient");

        entries.Where(e => e.Mode == "match").Select(e => e.FullUrl).ShouldBe(
            [.. EastObservations.Select(id => $"{east}/Observation/{id}"),
                .. WestObservations.Select(id => $"{west}/Observation/{id}")],
            ignoreOrder: true);
        entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).Distinct().ShouldBe(
            [$"{east}/Patient/shared", $"{west}/Patient/shared", $"{east}/Patient/ep2", $"{west}/Patient/wp2", $"{east}/Patient/ep3", $"{west}/Patient/wp3"],
            ignoreOrder: true);
        entries.ShouldAllBe(e => e.Mode == "match" || e.Mode == "include");
    }

    [Fact]
    public async Task RevInclude_ForOneOwnersPatient_FindsItsLocalSpellingsAndTheOtherOwnersAbsoluteOne()
    {
        await using var rig = new CatalogBackendRig();
        Witnesses(rig);
        using SearchHost host = await StartAdmittedAsync(rig);
        string east = rig.Owners.East.BaseUrl;
        string west = rig.Owners.West.BaseUrl;

        // Ana is east's shared Patient only; west's Patient with the same id must not pull east's references to it.
        IReadOnlyList<(string FullUrl, string Mode)> entries = await ReadAllAsync(host, "/Patient?given=Ana&_revinclude=Observation:subject");

        entries.Where(e => e.Mode == "match").Select(e => e.FullUrl).ShouldBe([$"{east}/Patient/shared"]);
        entries.Where(e => e.Mode == "include").Select(e => e.FullUrl).ShouldBe(
            [$"{east}/Observation/e-rel", $"{east}/Observation/e-own", $"{west}/Observation/w-for"], ignoreOrder: true);
    }

    [Fact]
    public async Task ForwardChain_MatchesObservationsThatReferenceTheChainedPatientOnItsOwnerOnly()
    {
        await using var rig = new CatalogBackendRig();
        Witnesses(rig);
        using SearchHost host = await StartAdmittedAsync(rig);
        string east = rig.Owners.East.BaseUrl;
        string west = rig.Owners.West.BaseUrl;

        // Bo is west's shared Patient only.
        int eastBefore = rig.Owners.East.Requests.Count;
        int westBefore = rig.Owners.West.Requests.Count;
        IReadOnlyList<(string FullUrl, string Mode)> entries = await ReadAllAsync(host, "/Observation?subject:Patient.name=Bo");

        entries.ShouldAllBe(e => e.Mode == "match");
        entries.Select(e => e.FullUrl).ShouldBe(
            [$"{east}/Observation/e-for", $"{west}/Observation/w-rel", $"{west}/Observation/w-own"], ignoreOrder: true);
        ShouldSendNoRelativeLookup(rig.Owners.East.Requests.Skip(eastBefore));
        ShouldSendNoRelativeLookup(rig.Owners.West.Requests.Skip(westBefore));
    }

    /// <summary>
    /// Admission measures each owner's relative, own-absolute and other-owner absolute lookup once per pair and logs the
    /// observed table, sanitized; the relative form is measured, never certified, and never sent at request time.
    /// </summary>
    [Fact]
    public async Task AWitnessedAdmission_LogsEachOwnersMeasuredLookupForms()
    {
        await using var rig = new CatalogBackendRig();
        Witnesses(rig);
        using var logs = new CapturedLogs();
        using SearchHost host = await StartAdmittedAsync(rig, logs);

        string[] forms = [.. logs.Entries.Select(e => e.Message).Where(m => m.Contains("lookup forms", StringComparison.Ordinal))];

        forms.ShouldContain(m => m.Contains("shard east (k7q2) vs shard west (p5w8): relative=own+foreign own-absolute=own-only foreign-absolute=foreign-only", StringComparison.Ordinal));
        forms.ShouldContain(m => m.Contains("shard west (p5w8) vs shard east (k7q2): relative=own+foreign own-absolute=own-only foreign-absolute=foreign-only", StringComparison.Ordinal));
        forms.ShouldAllBe(m => !m.Contains("shared", StringComparison.Ordinal) && !m.Contains("127.0.0.1", StringComparison.Ordinal));
        int eastBefore = rig.Owners.East.Requests.Count;
        int westBefore = rig.Owners.West.Requests.Count;
        foreach (string search in new[] { "/Patient?given=Ana&_revinclude=Observation:subject", "/Observation?subject:Patient.name=Bo", "/Patient?_has:Observation:subject:code=c-e-for" })
        {
            await ReadAllAsync(host, search);
        }

        ShouldSendNoRelativeLookup(rig.Owners.East.Requests.Skip(eastBefore));
        ShouldSendNoRelativeLookup(rig.Owners.West.Requests.Skip(westBefore));
    }

    /// <summary>
    /// A Patient inventory row-capped before the shared id proves nothing absent: the Patient view, with a warning naming the
    /// bound and the pair, never the "no witnesses" information an inventory read to its end would give.
    /// </summary>
    [Fact]
    public async Task APatientInventoryTruncatedBeforeTheSharedId_KeepsThePatientView_WithATruncationWarning()
    {
        await using var rig = new CatalogBackendRig();
        var world = new ReferenceWitnessWorld(rig.Owners.East, rig.Owners.West);
        ReferenceWitnessWorld.AddFillerPatients(world.West);
        world.Seed();
        rig.Owners.Override = world.Answer;
        using var logs = new CapturedLogs();
        using SearchHost host = await StartAdmittedAsync(rig, logs);

        (string Category, LogLevel Level, string Message) fallback = await logs.WaitForAsync(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));

        fallback.Level.ShouldBe(LogLevel.Warning);
        fallback.Message.ShouldContain("no witness set within the inventory bound (64 rows; truncated); shard west (p5w8) against shard east (k7q2); partial witnesses seen: no");
        fallback.Message.ShouldNotContain("no witnesses (complete inventory)");
        rig.Owners.West.Requests.ShouldAllBe(r => !r.Target.Contains("Observation", StringComparison.Ordinal), "no Observation is read for a pair whose prefixes share no Patient");
        foreach (string search in ReferencePathSearchTargets)
        {
            await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, search);
        }
    }

    /// <summary>
    /// West's witness Observations sit after the inventory's row bound: the prefix holds the shared Patient but no complete
    /// witness set, so the Patient view is kept with a truncation warning that says partial witnesses were seen.
    /// </summary>
    [Fact]
    public async Task AnObservationWitnessAfterTheRowBound_KeepsThePatientView_WithATruncationWarning()
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        List<StoredObservation> seeded = [.. world.West.Observations];
        world.West.Observations.Clear();
        ReferenceWitnessWorld.AddFillerObservations(world.West);
        world.West.Observations.AddRange(seeded);
        using var logs = new CapturedLogs();
        using SearchHost host = await StartAdmittedAsync(rig, logs);

        (string Category, LogLevel Level, string Message) fallback = await logs.WaitForAsync(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));

        fallback.Level.ShouldBe(LogLevel.Warning);
        fallback.Message.ShouldContain("no witness set within the inventory bound (64 rows; truncated); shard west (p5w8) against shard east (k7q2); partial witnesses seen: yes");
        (await host.GetAsync("/Patient?name=Orchid", host.Token())).StatusCode.ShouldBe(HttpStatusCode.OK);
        foreach (string search in ReferencePathSearchTargets)
        {
            await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, search);
        }
    }

    /// <summary>
    /// A complete witness set sits inside west's prefix and the inventory continues past the row bound: the witnesses exist,
    /// but what a lookup must return cannot be derived from a prefix, so the host stays cold rather than falling back.
    /// </summary>
    [Fact]
    public async Task ACompleteWitnessSetInsideATruncatedPrefix_LeavesTheHostCold()
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        ReferenceWitnessWorld.AddFillerObservations(world.West);
        using var logs = new CapturedLogs();
        using SearchHost host = rig.Start(setup => setup.ConfigureServices = services => services.AddSingleton<ILoggerProvider>(logs));

        (string Category, LogLevel Level, string Message) refusal = await logs.WaitForAsync(e => e.Message.Contains("admission refused", StringComparison.Ordinal));

        refusal.Message.ShouldContain("probe Budget failed on shard west (p5w8) against shard east (k7q2)");
        logs.Entries.ShouldNotContain(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));
        await ShouldStayColdAsync(host);
    }

    /// <summary>
    /// An owner's codings outgrow the bounded code-pair search and nothing read proves the witnesses absent: no witness set was
    /// found before the probe budget ran out, so the Patient view is kept with a truncation warning, not a cold host.
    /// </summary>
    [Theory]
    [InlineData("an inventory with more codings than the witness search reads", "east", "west")]
    [InlineData("an inventory with more codings than the witness search reads on the second owner", "west", "east")]
    public async Task CodingsBeyondTheSearchBound_KeepThePatientView_WithABudgetWarning(string mutation, string owner, string other)
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.Break(mutation);
        using var logs = new CapturedLogs();
        using SearchHost host = await StartAdmittedAsync(rig, logs);

        (string Category, LogLevel Level, string Message) fallback = await logs.WaitForAsync(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));

        fallback.Level.ShouldBe(LogLevel.Warning);
        fallback.Message.ShouldContain($"no witness set found before the probe budget ran out (truncated); shard {owner} ({Alias(owner)}) against shard {other} ({Alias(other)}); partial witnesses seen: yes");
        logs.Entries.ShouldNotContain(e => e.Message.Contains("admission refused", StringComparison.Ordinal));
        await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, ReferencePathSearchTargets[0]);
    }

    /// <summary>
    /// The stock catalog certifies reference lists of at most three alternatives: a revinclude page of three Patients is served,
    /// one of four is refused with 400 too-costly before any source lookup is sent, never split or truncated.
    /// </summary>
    [Fact]
    public async Task RevInclude_OnAPageOfMoreThanThreeMatches_IsTooCostly_WhileThreeAreServed()
    {
        await using var rig = new CatalogBackendRig();
        Witnesses(rig);
        using SearchHost host = await StartAdmittedAsync(rig);

        SearchResult three = await host.GetAsync("/Patient?_revinclude=Observation:subject&_count=3", host.Token());
        int eastBefore = rig.Owners.East.Requests.Count;
        int westBefore = rig.Owners.West.Requests.Count;
        SearchResult four = await host.GetAsync("/Patient?_revinclude=Observation:subject&_count=4", host.Token());

        three.StatusCode.ShouldBe(HttpStatusCode.OK);
        four.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        four.IssueCode.ShouldBe("too-costly");
        rig.Owners.East.Requests.Skip(eastBefore).Concat(rig.Owners.West.Requests.Skip(westBefore))
            .ShouldAllBe(r => !r.Target.Contains("Observation", StringComparison.Ordinal), "no source lookup was sent for the refused page");
    }

    /// <summary>
    /// A distributed forward chain whose witnesses would put more than three alternatives in an owner's list is refused with
    /// 400 too-costly before any primary is sent; three witnesses are served.
    /// </summary>
    [Fact]
    public async Task ForwardChain_WithMoreThanThreeWitnesses_IsTooCostly_WhileThreeAreServed()
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        for (int i = 0; i < 4; i++)
        {
            world.East.AddPatient($"quad-{i}", "Quad", "Q");
        }

        world.East.AddPatient("trio-0", "Trio", "T");
        world.East.AddPatient("trio-1", "Trio", "T");
        world.West.AddPatient("trio-2", "Trio", "T");
        using SearchHost host = await StartAdmittedAsync(rig);

        SearchResult three = await host.GetAsync("/Observation?subject:Patient.name=Trio", host.Token());
        int eastBefore = rig.Owners.East.Requests.Count;
        int westBefore = rig.Owners.West.Requests.Count;
        SearchResult four = await host.GetAsync("/Observation?subject:Patient.name=Quad", host.Token());

        three.StatusCode.ShouldBe(HttpStatusCode.OK);
        four.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        four.IssueCode.ShouldBe("too-costly");
        rig.Owners.East.Requests.Skip(eastBefore).Concat(rig.Owners.West.Requests.Skip(westBefore))
            .ShouldAllBe(r => !r.Target.Contains("Observation", StringComparison.Ordinal), "no primary was sent for the refused chain");
    }

    [Fact]
    public async Task ReverseChain_WithACrossOwnerOnlyWitness_YieldsTheOtherOwnersPatientOnly()
    {
        await using var rig = new CatalogBackendRig();
        Witnesses(rig);
        using SearchHost host = await StartAdmittedAsync(rig);

        // c-e-for is stored only on east's Observation that references west's shared Patient by west's absolute URL.
        IReadOnlyList<(string FullUrl, string Mode)> entries = await ReadAllAsync(host, "/Patient?_has:Observation:subject:code=c-e-for");

        entries.ShouldHaveSingleItem().ShouldBe((rig.Owners.West.BaseUrl + "/Patient/shared", "match"));
    }

    [Theory]
    [MemberData(nameof(CountSearches))]
    public async Task CountsAndTotals_StayRefusedOnTheAdmittedHost(string search)
    {
        await using var rig = new CatalogBackendRig();
        Witnesses(rig);
        using SearchHost host = await StartAdmittedAsync(rig);

        await ShouldBeRefusedBeforeOwnerIoAsync(rig, host, search);
    }

    [Theory]
    [MemberData(nameof(UnrelatedRefusals))]
    public async Task UnrelatedSearches_StayRefusedOnTheAdmittedHost(string search)
    {
        await using var rig = new CatalogBackendRig();
        Witnesses(rig);
        using SearchHost host = await StartAdmittedAsync(rig);

        SearchResult refused = await host.GetAsync(search, host.Token());

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// Every broken witness behavior leaves the host cold (no partial federation), and the refusal is diagnosable from the
    /// log alone: it names the step and the owners, and carries no id, query value, URL or credential.
    /// </summary>
    [Theory]
    [MemberData(nameof(Mutations))]
    public async Task AWitnessThatFailsAProbe_LeavesTheHostCold_AndLogsTheOwnerPairAndProbe(string mutation, string probe, string owner, string other)
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        world.Break(mutation);
        using var logs = new CapturedLogs();
        using SearchHost host = rig.Start(setup => setup.ConfigureServices = services => services.AddSingleton<ILoggerProvider>(logs));

        (string Category, LogLevel Level, string Message) refusal = await logs.WaitForAsync(e => e.Message.Contains("admission refused", StringComparison.Ordinal));

        refusal.Level.ShouldBe(LogLevel.Warning);
        refusal.Message.ShouldContain($"probe {probe} failed on shard {owner} ({Alias(owner)}) against shard {other} ({Alias(other)})");
        foreach (string secret in new[] { "shared", "Orchid", "c-e-", "c-w-", "e-for", "w-for", rig.Owners.East.BaseUrl, rig.Owners.West.BaseUrl, "127.0.0.1", "Bearer" })
        {
            refusal.Message.ShouldNotContain(secret);
        }

        await ShouldStayColdAsync(host);
    }

    /// <summary>
    /// A credential outage on the exchange after a witnessed Observation probe's request is a sanitized refusal of that probe,
    /// not a worker fault: the warning names the probe and pair, and the next attempt admits the host.
    /// </summary>
    [Theory]
    [InlineData("/fhir/Observation?_count=1", 2, "StrictHandling")]
    [InlineData("/fhir/Observation?_sort=_lastUpdated&_count=1", 1, "LastUpdatedReplay")]
    public async Task ACredentialOutageDuringAnObservationProbe_IsARefusal_NotAWorkerFault(string answered, int occurrence, string probe)
    {
        await using var rig = new CatalogBackendRig();
        ReferenceWitnessWorld world = Witnesses(rig);
        int seen = 0;
        int armed = 0;
        // East's strict control is its second unfiltered Observation search (the inventory is the first), so the next
        // acquisition is the challenge's; after the sorted replay start it is the cursor redemption's.
        world.BeforeHead = (owner, request) =>
        {
            if (ReferenceEquals(owner, world.East) && request.Target == answered && Interlocked.Increment(ref seen) == occurrence)
            {
                Volatile.Write(ref armed, 1);
            }

            return null;
        };
        rig.Credentials.Acquire = _ => Interlocked.Exchange(ref armed, 0) == 1
            ? throw new ShardCredentialException(ShardCredentialFailure.TokenUnavailable)
            : ValueTask.FromResult(Shards.UnitTests.Http.SyntheticCredentials.Token);
        using var logs = new CapturedLogs();
        using SearchHost host = await StartAdmittedAsync(rig, logs);

        (string Category, LogLevel Level, string Message) refusal = logs.Entries.Single(e => e.Message.Contains("admission refused", StringComparison.Ordinal));
        refusal.Level.ShouldBe(LogLevel.Warning);
        refusal.Message.ShouldContain($"probe {probe} failed on shard east (k7q2) against shard west (p5w8)");
    }

    [Fact]
    public async Task ARegistryWithLinkBaseAliases_LeavesTheHostCold()
    {
        await using var rig = new CatalogBackendRig();
        Witnesses(rig);
        using var logs = new CapturedLogs();
        using SearchHost host = rig.Start(setup =>
        {
            setup.Settings["Federation:Shards:1:LinkBaseAliases:0"] = "https://alias.west.example/fhir";
            setup.ConfigureServices = services => services.AddSingleton<ILoggerProvider>(logs);
        });

        (string Category, LogLevel Level, string Message) refusal = await logs.WaitForAsync(e => e.Message.Contains("admission refused", StringComparison.Ordinal));

        refusal.Level.ShouldBe(LogLevel.Warning);
        refusal.Message.ShouldContain("probe Aliases failed on shard west (p5w8) against shard east (k7q2)");
        refusal.Message.ShouldNotContain("alias.west.example");
        await ShouldStayColdAsync(host);
    }

    // Request-time lookups emit only absolute references: a relative subject value is never sent.
    private static void ShouldSendNoRelativeLookup(IEnumerable<Shards.UnitTests.Http.RecordedRequest> requests) =>
        requests.ShouldAllBe(r => !r.Target.Contains("subject=Patient", StringComparison.Ordinal), "relative references are never sent at request time");

    private static string Alias(string shard) => shard switch
    {
        "east" => "k7q2",
        "west" => "p5w8",
        _ => shard,
    };

    private static ReferenceWitnessWorld Witnesses(CatalogBackendRig rig)
    {
        ReferenceWitnessWorld world = new ReferenceWitnessWorld(rig.Owners.East, rig.Owners.West).Seed();
        rig.Owners.Override = world.Answer;
        return world;
    }

    // The witnessed admission makes about a hundred owner exchanges, so under a loaded parallel suite it can outlast the
    // host's default readiness wait; this waits longer, for readiness only. Logs, when given, capture the host's entries.
    private static async Task<SearchHost> StartAdmittedAsync(CatalogBackendRig rig, CapturedLogs? logs = null)
    {
        SearchHost? host = rig.Start(setup =>
        {
            if (logs is not null)
            {
                setup.ConfigureServices = services => services.AddSingleton<ILoggerProvider>(logs);
            }
        });
        try
        {
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            guard.CancelAfter(TimeSpan.FromSeconds(90));
            while (true)
            {
                using HttpResponseMessage ready = await host.Client.GetAsync(new Uri("/health/ready", UriKind.Relative), guard.Token);
                if (ready.IsSuccessStatusCode)
                {
                    SearchHost admitted = host;
                    host = null;
                    return admitted;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20), guard.Token);
            }
        }
        finally
        {
            host?.Dispose();
        }
    }

    private static async Task ShouldStayColdAsync(SearchHost host)
    {
        using HttpResponseMessage ready = await host.Client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
        ready.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        SearchResult search = await host.GetAsync("/Patient?name=Orchid", host.Token());
        search.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    private static async Task ShouldBeRefusedBeforeOwnerIoAsync(CatalogBackendRig rig, SearchHost host, string search)
    {
        int eastBefore = rig.Owners.East.Requests.Count;
        int westBefore = rig.Owners.West.Requests.Count;

        SearchResult refused = await host.GetAsync(search, host.Token());

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("not-supported");
        rig.Owners.East.Requests.Count.ShouldBe(eastBefore);
        rig.Owners.West.Requests.Count.ShouldBe(westBefore);
    }

    // Every page's entries, following next to the end, with each entry's search mode.
    private static async Task<IReadOnlyList<(string FullUrl, string Mode)>> ReadAllAsync(SearchHost host, string search)
    {
        var entries = new List<(string FullUrl, string Mode)>();
        string? next = search;
        while (next is not null)
        {
            SearchResult page = await host.GetAsync(next, host.Token());
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            if (page.Json.TryGetProperty("entry", out JsonElement found))
            {
                entries.AddRange(found.EnumerateArray().Select(e =>
                    (e.GetProperty("fullUrl").GetString()!, e.GetProperty("search").GetProperty("mode").GetString()!)));
            }

            next = page.Link("next") is { } link ? SearchHost.ToLocal(link) : null;
        }

        return entries;
    }
}
