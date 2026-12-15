using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Adapters;

/// <summary>
/// Three owners, where witness absence for one pair must settle the Patient-only fallback whatever another pair's coding
/// index would cost, in any registry order.
/// </summary>
public sealed class PrototypeReferenceThreeOwnerTests
{
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");

    /// <summary>
    /// East and west form a viable pair; north shares no Patient id with either. North's completed Patient inventory proves
    /// its pairs absent, so the Patient view is admitted from the Patient inventories alone, before any Observation is read,
    /// logged as proven absence naming north's first pair, in either registry order.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APairWithoutASharedPatient_SettlesThePatientView_BeforeAnyObservationIo(bool northFirst)
    {
        await using var owners = new PrototypeOwners();
        await using var north = new LoopbackFhirServer();
        var world = new ReferenceWitnessWorld(owners.East, owners.West).Seed();
        owners.Override = world.Answer;
        var third = new WitnessOwner("north", north, countWithSummary: true) { MetadataFixture = "east" };
        third.AddPatient("np1", "North", "Una");
        third.AddPatient("np2", "Nash", "Vi");
        third.AddPatient("np3", "Nye", "Wes");
        third.AddObservation("n-rel", "Patient/np1", "c-n-rel");
        north.Router = request => third.Answer(request, beforeHead: null)?.KeepingAlive();

        ShardOptions[] eastWest = [.. owners.ShardOptions()];
        ShardOptions northOptions = new()
        {
            Id = "north",
            Alias = "n3x9",
            BaseUrl = north.BaseUrl,
            Profile = PrototypeBackendCatalog.Profiles[0].Name,
            Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://synthetic.example" },
        };
        ShardOptions[] options = northFirst ? [northOptions, .. eastWest] : [.. eastWest, northOptions];
        ShardRegistry registry = ShardRegistry.Create(options, PrototypeBackendCatalog.Profiles);
        using MultiShardHttpClient router = PrototypeOwners.CreateRouter(registry, new SyntheticCredentials(), AdapterRig.Patience, 1L << 20, new ShardRequestLimits(8192, 8192));
        using var logs = new CapturedLogs();
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton(registry)
            .AddSingleton<IFederationSearchSpecification>(TestSpecifications.R4)
            .AddSingleton<TimeProvider>(new ManualTimeProvider())
            .AddLogging(logging => logging.AddProvider(logs))
            .AddShardCapabilityRefresh((_, shard) => router.GetClient(shard))
            .BuildServiceProvider();
        ShardCapabilityRefresher refresher = services.GetRequiredService<ShardCapabilityRefresher>();
        using var stop = new CancellationTokenSource();
        Task run = refresher.RunAsync(stop.Token);
        try
        {
            await AdapterRig.UntilAsync(() => refresher.Current.Shards.Values.All(e => e.Evidence is not null), TestContext.Current.CancellationToken);

            PrototypeBackendAdmission admission = (await PrototypeBackendCatalog.TryAdmitAsync(router, refresher, TestContext.Current.CancellationToken)).ShouldNotBeNull();

            string logged = string.Join(Environment.NewLine, logs.Entries.Select(e => e.Message));
            admission.ReadableResourceTypes.ShouldBe([Patient]);
            logged.ShouldContain("no witnesses (complete inventory); shard east (k7q2) has no complete witness set against shard north (n3x9); missing shared-patient", customMessage: logged);
            logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, logged);
            owners.East.Requests.Concat(owners.West.Requests).Concat(north.Requests)
                .ShouldAllBe(r => !r.Target.Contains("Observation", StringComparison.Ordinal), logged);
        }
        finally
        {
            await stop.CancelAsync();
            await run.WaitAsync(AdapterRig.Patience, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Three owners each holding the shared Patient and an absolute reference to every other owner's: every physical source,
    /// a third owner included, is verified for every pair's lookups, and the reference view is admitted.
    /// </summary>
    [Fact]
    public async Task ThreeOwnersWithCompleteWitnesses_AdmitTheReferenceView()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync();

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(2, rig.AllLogs());
    }

    /// <summary>
    /// Negative control: north answers every lookup with an own-side alternative in full, but drops the later arm when every
    /// alternative names another owner's Patient. Only the lookup the served revinclude sends north for east's and west's
    /// colliding Patients exposes it, so that lookup is verified on north too, and the host stays cold.
    /// </summary>
    [Fact]
    public async Task AThirdOwnerThatDropsAnAllForeignArm_LeavesTheHostCold()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(r => r.North.DropsLaterArmsWhenAllForeign = true);

        (await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken)).ShouldBeNull(rig.AllLogs());

        rig.SingleWarning().ShouldContain("probe ReferenceLookup failed on shard north (n3x9) against shard east (k7q2)");
    }

    /// <summary>
    /// Negative control: north answers every list in full unless it names Patients under three different bases, its own and
    /// both other owners'. A served revinclude page with one Patient from each owner sends north exactly such a list, so every
    /// source is verified with one, and the host stays cold.
    /// </summary>
    [Fact]
    public async Task AThirdOwnerThatDropsAnArmOnlyAcrossThreeBases_LeavesTheHostCold()
    {
        // Each owner's shared Patient has its own family name, so no other probe happens to send a list across three bases.
        string[] families = ["Alder", "Beech", "Cherry"];
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(r =>
        {
            WitnessOwner[] owners = [r.World.East, r.World.West, r.North];
            for (int i = 0; i < owners.Length; i++)
            {
                owners[i].Patients[0] = owners[i].Patients[0] with { Family = families[i] };
            }

            r.North.DropsAnArmAcrossThreeBases = true;
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldBeNull($"certified readable types: {string.Join(",", admission?.ReadableResourceTypes.Select(t => t.Value) ?? [])}");
        rig.SingleWarning().ShouldContain("probe ReferenceLookup failed on shard north (n3x9) against shard east (k7q2)", customMessage: rig.AllLogs());
    }

    /// <summary>
    /// North stores no reference to west's shared Patient, so the lookups the served revinclude sends north for east's and
    /// west's colliding Patients lack a positive row for one arm and an excluded row for the other: the witness set is
    /// incomplete, and the Patient view is kept with the missing same-id control named.
    /// </summary>
    [Fact]
    public async Task AThirdOwnerWithoutAReferenceToOneArm_KeepsThePatientView()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(r => r.North.Observations.RemoveAll(o => o.Id == "north-for-west"));

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(1, rig.AllLogs());
        rig.AllLogs().ShouldContain("shard north (n3x9) has no complete witness set against shard west (p5w8); missing same-id-control");
    }

    /// <summary>
    /// Four owners, each storing references to its own Patients and to every other owner's: one list of every composition
    /// is verified on every source, a list naming three other owners included, and every owner's token lists of one to three
    /// alternatives and the four-arm control, within the run's budget, and the full view is admitted.
    /// </summary>
    [Fact]
    public async Task FourOwnersWithCompleteWitnesses_AdmitTheFullView_WithinTheBudget()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(null, "north", "south");
        int[] before = [.. rig.Servers.Select(server => server.Requests.Count)];

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        int[] sent = [.. rig.Servers.Select((server, i) => server.Requests.Count - before[i])];
        string counts = $"requests per owner: {string.Join(", ", sent)} (total {sent.Sum()})";
        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(2, rig.AllLogs());
        TokenListsAreCertified(admission.SearchCapabilities).ShouldBeTrue(rig.AllLogs());
        sent.Sum().ShouldBeLessThanOrEqualTo(2048, counts);
    }

    /// <summary>
    /// The reverse-chain probe needs a terminal whose target set is known and within the bound. East's only Observation storing
    /// west's absolute spelling of the shared Patient is <c>dup-for</c>, an id every owner also holds, each naming another of
    /// west's Patients, so its <c>_has</c> would send west four ids, over the bound; and north floods its answer to that id, so
    /// the resolver would refuse for source rows, an unrelated reason. Such a terminal is no witness: the reference view is kept,
    /// logged as missing <c>reverse-chain-terminal</c> (incomplete, not cold), and no reverse probe is sent.
    /// </summary>
    [Fact]
    public async Task AnOverCapReverseTerminal_IsNoWitness_SoAnUnrelatedRefusalCannotCertifyHas()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(
            r =>
            {
                WitnessOwner east = r.World.East;
                WitnessOwner west = r.World.West;
                east.Observations.RemoveAll(o => o.Id == "east-for-west");
                east.AddObservation("dup-for", $"{west.BaseUrl}/Patient/{ReferenceWitnessWorld.SharedId}", "c-dup-east");
                west.AddObservation("dup-for", "Patient/west-p2", "c-dup-west");
                r.Extras["north"].AddObservation("dup-for", $"{west.BaseUrl}/Patient/west-p3", "c-dup-north");
                r.Extras["south"].AddObservation("dup-for", $"{west.BaseUrl}/Patient/west-p4", "c-dup-south");
                r.Extras["north"].FloodsIdSearchFor = "dup-for";
            },
            "north",
            "south");

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(2, rig.AllLogs());
        TokenListsAreCertified(admission.SearchCapabilities).ShouldBeFalse(rig.AllLogs());
        rig.AllLogs().ShouldContain("shard east (k7q2) has no complete token witness set against shard west (p5w8); missing reverse-chain-terminal", customMessage: rig.AllLogs());
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, rig.AllLogs());
        rig.Servers.SelectMany(server => server.Requests).ShouldNotContain(request => request.Target.Contains("_id=dup-for", StringComparison.Ordinal));
    }

    /// <summary>Whether a view plans a three-alternative token list, <c>_include</c> and <c>_has</c>, and refuses a four-alternative list.</summary>
    internal static bool TokenListsAreCertified(SearchCapabilities view)
    {
        var planner = new SearchPlanner(view, new ChainResolutionOptions(), new LimitOptions());
        bool Plans(string type, string query) => planner.Plan(ResourceType.Parse(type), SearchQuery.Parse(query).Query!).Plan is not null;
        return Plans("Observation", "code=a,b,c") && Plans("Patient", "_id=a,b,c") && Plans("Observation", "_include=Observation:subject:Patient")
            && Plans("Patient", "_has:Observation:subject:code=a") && !Plans("Observation", "code=a,b,c,d");
    }

    /// <summary>
    /// Negative control: north answers every list in full unless it names one id under three other owners' bases, none its
    /// own. A served revinclude page holding the same Patient id from east, west and south sends north exactly such a list,
    /// so every source of a four-owner registry is verified with one, and the host stays cold.
    /// </summary>
    [Fact]
    public async Task AnOwnerThatDropsAnArmOnlyWhenThreeForeignBasesShareAnId_LeavesTheHostCold()
    {
        // Each owner's shared Patient has its own family name, so no other probe happens to send a list naming one id under
        // three foreign bases.
        string[] families = ["Alder", "Beech", "Cherry", "Damson"];
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(
            r =>
            {
                for (int i = 0; i < r.All.Count; i++)
                {
                    r.All[i].Patients[0] = r.All[i].Patients[0] with { Family = families[i] };
                }

                r.North.DropsAnArmWhenThreeForeignBasesShareAnId = true;
            },
            "north",
            "south");

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldBeNull($"certified readable types: {string.Join(",", admission?.ReadableResourceTypes.Select(t => t.Value) ?? [])}");
        rig.SingleWarning().ShouldContain("probe ReferenceLookup failed on shard north (n3x9) against shard east (k7q2)", customMessage: rig.AllLogs());
    }

    /// <summary>
    /// East references id <c>aa</c> only under west's and north's bases, and matches an id two other owners' bases share in a
    /// list of three by id alone. A list naming west/aa and north/aa beside another Patient would pass, as no row names
    /// <c>aa</c> under any other base; the served page holding west/shared and north/shared would then also return east's own
    /// <c>shared</c> rows. Every such group needs a row under a base it leaves out, which the list must exclude, so the host
    /// stays cold (or, with no such row anywhere, keeps the Patient view): never certified.
    /// </summary>
    [Fact]
    public async Task AnOwnerThatIgnoresTheBaseForAnIdOtherOwnersShareInATriple_IsNeverCertified()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(
            r =>
            {
                WitnessOwner east = r.World.East;
                east.AddObservation("east-aa-west", $"{r.World.West.BaseUrl}/Patient/aa", "c-east-aa-west");
                east.AddObservation("east-aa-north", $"{r.North.BaseUrl}/Patient/aa", "c-east-aa-north");
                east.IgnoresTheBaseForAnIdForeignBasesShareInATriple = true;
            },
            "north");

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        (admission?.ReadableResourceTypes.Length ?? 0).ShouldBeLessThan(2, rig.AllLogs());
        rig.SingleWarning().ShouldContain("probe ReferenceLookup failed on shard east (k7q2)", customMessage: rig.AllLogs());
    }

    /// <summary>
    /// East matches a list of two of west's Patients by id alone, and every other list exactly. A list of two Patients of one
    /// other owner can name north's or west's; a served revinclude page holding two of west's sends east exactly the list it
    /// over-matches. Every assignment of other owners to a shape is verified, not one, so the host stays cold.
    /// </summary>
    [Theory]
    [InlineData("west")]
    [InlineData("north")]
    public async Task ASourceThatIgnoresTheBaseForTwoOfOneParticularOtherOwner_IsNeverCertified(string scoped)
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(
            r => r.World.East.IgnoresTheBaseForTwoUnderThisBase = (scoped == "west" ? r.World.West : r.North).BaseUrl,
            "north");

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldBeNull(rig.AllLogs());
        rig.SingleWarning().ShouldContain("probe ReferenceLookup failed on shard east (k7q2)", customMessage: rig.AllLogs());
    }

    /// <summary>
    /// East references ids <c>aa</c> and <c>bb</c> under west's and north's bases but never under its own, and answers a list
    /// of two of one other owner's Patients with its own rows naming the same ids as well. A list of west's aa and bb would
    /// pass, since east stores nothing for them to over-match; the served page holding west's shared and x2 Patients would
    /// then also return east's own rows. Every arm needs its id stored under every base the list leaves out, east's own
    /// included, so the host is never certified.
    /// </summary>
    [Fact]
    public async Task ASourceThatAddsItsOwnRowsToTwoOfOneOtherOwner_IsNeverCertified()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(
            r =>
            {
                WitnessOwner east = r.World.East;
                foreach (WitnessOwner other in new[] { r.World.West, r.North })
                {
                    foreach (string id in (string[])["aa", "bb"])
                    {
                        east.AddObservation($"east-{other.Name}-{id}", $"{other.BaseUrl}/Patient/{id}", $"c-east-{other.Name}-{id}");
                    }
                }

                east.AddsOwnMatchesForTwoOfOneForeignBase = true;
            },
            "north");

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        (admission?.ReadableResourceTypes.Length ?? 0).ShouldBeLessThan(2, rig.AllLogs());
    }

    /// <summary>
    /// Each pair of owners collides on its own Patient id: east and west on aw, east and north on en, west and north on wn,
    /// and every owner stores every one of them under every base. North stores east's aw only in a versioned absolute
    /// spelling. The classifier reads it as east's Patient, so every base is covered semantically, but the lookup the served
    /// revinclude sends north for east's and west's aw names the unversioned URL, which no row on north stores: that arm has
    /// no exact positive there, and east and west share no other id. The witness set is incomplete: the Patient view is
    /// kept, and the reference view is never certified.
    /// </summary>
    [Fact]
    public async Task AThirdOwnerWithOnlyAVersionedSpellingOfAnArm_KeepsThePatientView()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(r =>
        {
            WitnessOwner east = r.World.East;
            WitnessOwner west = r.World.West;
            WitnessOwner north = r.North;
            (string Id, string Family, WitnessOwner[] Holders)[] pairs =
                [("aw", "Aw", [east, west]), ("en", "En", [east, north]), ("wn", "Wn", [west, north])];
            foreach (WitnessOwner owner in r.All)
            {
                owner.Patients.Clear();
                owner.Observations.Clear();
            }

            foreach ((string id, string family, WitnessOwner[] holders) in pairs)
            {
                foreach (WitnessOwner holder in holders)
                {
                    holder.AddPatient(id, family, "G");
                }

                foreach (WitnessOwner owner in r.All)
                {
                    owner.AddObservation($"{owner.Name}-{id}-rel", $"Patient/{id}", $"c-{owner.Name}-{id}-rel");
                    foreach (WitnessOwner named in r.All)
                    {
                        owner.AddObservation($"{owner.Name}-{id}-{named.Name}", $"{named.BaseUrl}/Patient/{id}", $"c-{owner.Name}-{id}-{named.Name}");
                    }
                }
            }

            int at = north.Observations.FindIndex(o => o.Id == "north-aw-east");
            north.Observations[at] = north.Observations[at] with { Subject = $"{east.BaseUrl}/Patient/aw/_history/1" };
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(1, rig.AllLogs());
        rig.AllLogs().ShouldContain("shard north (n3x9) has no complete witness set against shard east (k7q2); missing third-party-foreign-absolute", customMessage: rig.AllLogs());
    }

    /// <summary>The same three pair ids with every spelling exact: the reference view is certified, so the case above is decided by the versioned spelling alone.</summary>
    [Fact]
    public async Task ThreePairsWithTheirOwnIds_AndEverySpellingExact_AreCertified()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(r =>
        {
            WitnessOwner east = r.World.East;
            WitnessOwner west = r.World.West;
            WitnessOwner north = r.North;
            (string Id, string Family, WitnessOwner[] Holders)[] pairs =
                [("aw", "Aw", [east, west]), ("en", "En", [east, north]), ("wn", "Wn", [west, north])];
            foreach (WitnessOwner owner in r.All)
            {
                owner.Patients.Clear();
                owner.Observations.Clear();
            }

            foreach ((string id, string family, WitnessOwner[] holders) in pairs)
            {
                foreach (WitnessOwner holder in holders)
                {
                    holder.AddPatient(id, family, "G");
                }

                foreach (WitnessOwner owner in r.All)
                {
                    owner.AddObservation($"{owner.Name}-{id}-rel", $"Patient/{id}", $"c-{owner.Name}-{id}-rel");
                    foreach (WitnessOwner named in r.All)
                    {
                        owner.AddObservation($"{owner.Name}-{id}-{named.Name}", $"{named.BaseUrl}/Patient/{id}", $"c-{owner.Name}-{id}-{named.Name}");
                    }
                }
            }
        });

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(2, rig.AllLogs());
    }
    public static TheoryData<string> OrderScenarios => new() { "proven absence", "truncated inventories", "verification failure", "budget cutoff", "forward primaries" };

    /// <summary>
    /// North answers its metadata with a server error, so it publishes a failure instead of evidence: the rig's startup fails at
    /// once, not at the end of its patience, and disposes what it started (refresh loop, router, listeners) before it throws.
    /// </summary>
    [Fact]
    public async Task AStartupWhoseOwnerPublishesAFailure_FailsFast_AndDisposesTheRig()
    {
        ThreeOwnerRig? started = null;

        InvalidOperationException failed = await Should.ThrowAsync<InvalidOperationException>(() => ThreeOwnerRig.StartAsync(
                r =>
                {
                    started = r;
                    r.North.Server.Router = _ => ScriptedResponse.Status(500);
                },
                CancellationToken.None,
                "north")
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        failed.Message.ShouldContain("north");
        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    /// <summary>A startup cancelled while it waits for the owners disposes what it started before the cancellation propagates.</summary>
    [Fact]
    public async Task ACancelledStartup_DisposesTheRig()
    {
        ThreeOwnerRig? started = null;
        using var cancel = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => ThreeOwnerRig.StartAsync(
                r =>
                {
                    started = r;
                    cancel.Cancel();
                },
                cancel.Token,
                "north")
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    /// <summary>
    /// An extra owner named twice is refused before the rig exists, so before any owner's listener opens: no live server is
    /// overwritten by its namesake and leaked.
    /// </summary>
    [Fact]
    public async Task AnExtraOwnerNamedTwice_IsRefusedBeforeAnyListenerOpens()
    {
        ThreeOwnerRig? created = null;

        ArgumentException refused = await Should.ThrowAsync<ArgumentException>(() => ThreeOwnerRig.StartAsync(
                r => created = r,
                CancellationToken.None,
                "north",
                "north")
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        refused.ParamName.ShouldBe("extras");
        created.ShouldBeNull();
    }

    /// <summary>
    /// The same three owners under every registry order give the same admission outcome and the same admission log, line for
    /// line: which owner pair is named for a proven absence or a truncation warning, and which owner and probe for a failure or
    /// budget cutoff, never
    /// depends on how the registry lists them. Each scenario has two candidates for the entry, so an order-dependent choice
    /// shows.
    /// </summary>
    [Theory]
    [MemberData(nameof(OrderScenarios))]
    public async Task EveryRegistryOrderOfTheSameOwners_GivesTheSameOutcomeAndLog(string scenario)
    {
        string[][] orders =
        [
            ["east", "west", "north"], ["east", "north", "west"], ["west", "east", "north"],
            ["west", "north", "east"], ["north", "east", "west"], ["north", "west", "east"],
        ];
        string[]? first = null;
        foreach (string[] order in orders)
        {
            await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(
                r =>
                {
                    r.RegistryOrder = order;
                    switch (scenario)
                    {
                        case "proven absence":
                            r.World.East.Observations.RemoveAll(o => o.Id == "east-for-north");
                            r.World.West.Observations.RemoveAll(o => o.Id == "west-for-north");
                            break;
                        case "truncated inventories":
                            foreach (WitnessOwner owner in new[] { r.World.West, r.North })
                            {
                                owner.Observations.InsertRange(0, Enumerable.Range(0, 70).Select(i =>
                                    new StoredObservation($"{owner.Name}-filler-{i:00}", null, [$"c-{owner.Name}-filler"], "2026-01-01T00:00:00Z")));
                            }

                            break;
                        case "verification failure":
                            r.World.West.DropsLaterReferenceArms = true;
                            r.North.DropsLaterReferenceArms = true;
                            break;
                        case "forward primaries":
                            // The forward chain's primary on the shared name names all three shared Patients, the first
                            // list of that shape sent: west answers it wrongly and north pages it forever.
                            r.World.West.DropsArmsOfASharedTriple = true;
                            r.North.PagesForeverOnASharedTriple = true;
                            break;
                        case "budget cutoff":
                            r.World.West.EndlessReferenceLookups = true;
                            r.North.EndlessReferenceLookups = true;
                            break;
                    }
                },
                "north");

            PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

            string[] observed =
            [
                admission is null ? "cold" : string.Join(",", admission.ReadableResourceTypes.Select(t => t.Value)),
                .. rig.Logs.Entries.Where(e => e.Message.StartsWith("Prototype catalog", StringComparison.Ordinal)).Select(e => $"{e.Level} {e.Message}"),
            ];
            if (first is null)
            {
                first = observed;
            }
            else
            {
                observed.ShouldBe(first, $"registry order {string.Join(",", order)} against east,west,north");
            }
        }
    }

    /// <summary>
    /// East and west's shared Patient needs a reference to each on every other owner. North, whose Observation inventory is
    /// cut by the row bound, and south, read to its end, both lack the reference to west's; south and west are witnessed on
    /// another id of their own. South's complete inventory proves the witness set absent, whichever of the two the registry
    /// lists first: the Patient view as proven absence, never a truncation warning.
    /// </summary>
    [Theory]
    [InlineData("north", "south")]
    [InlineData("south", "north")]
    public async Task ACompleteOwnersProvenAbsence_WinsOverATruncatedOwner_InEitherOrder(string third, string fourth)
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(
            r =>
            {
                WitnessOwner west = r.World.West;
                WitnessOwner north = r.Extras["north"];
                WitnessOwner south = r.Extras["south"];
                foreach (WitnessOwner owner in new[] { south, west })
                {
                    WitnessOwner other = owner == south ? west : south;
                    owner.AddPatient("sw", "Sumac", "Su");
                    owner.AddObservation($"{owner.Name}-sw-rel", "Patient/sw", $"c-{owner.Name}-sw-rel");
                    owner.AddObservation($"{owner.Name}-sw-own", $"{owner.BaseUrl}/Patient/sw", $"c-{owner.Name}-sw-own");
                    owner.AddObservation($"{owner.Name}-sw-for", $"{other.BaseUrl}/Patient/sw", $"c-{owner.Name}-sw-for");
                }

                foreach (WitnessOwner witness in new[] { r.World.East, north })
                {
                    witness.AddObservation($"{witness.Name}-sw-south", $"{south.BaseUrl}/Patient/sw", $"c-{witness.Name}-sw-south");
                    witness.AddObservation($"{witness.Name}-sw-west", $"{west.BaseUrl}/Patient/sw", $"c-{witness.Name}-sw-west");
                }

                north.Observations.RemoveAll(o => o.Id == "north-for-west");
                south.Observations.RemoveAll(o => o.Id == "south-for-west");
                for (int i = 0; i < 70; i++)
                {
                    north.AddObservation($"north-filler-{i:00}", null, "c-north-filler");
                }
            },
            third,
            fourth);

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(1, rig.AllLogs());
        rig.AllLogs().ShouldContain("no witnesses (complete inventory); shard south (s6v1)", customMessage: rig.AllLogs());
        rig.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning, rig.AllLogs());
    }

    /// <summary>
    /// North no longer stores x3 under east's base or x2 under west's: of its ids only the shared one is stored under every
    /// registered base, so no list of two can have every excluded row on north, whichever owners it names. The witness set is
    /// incomplete and the Patient view is kept with the first such shape named.
    /// </summary>
    [Fact]
    public async Task ASourceWhoseForeignTwinsAreSplitAcrossOwners_KeepsThePatientView()
    {
        await using ThreeOwnerRig rig = await ThreeOwnerRig.StartAsync(
            r => r.Extras["north"].Observations.RemoveAll(o => o.Id is "north-east-x3" or "north-west-x2"),
            "north");

        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(rig.Router, rig.Refresher, TestContext.Current.CancellationToken);

        admission.ShouldNotBeNull(rig.AllLogs()).ReadableResourceTypes.Length.ShouldBe(1, rig.AllLogs());
        rig.AllLogs().ShouldContain("shard north (n3x9) has no complete witness set", customMessage: rig.AllLogs());
        rig.AllLogs().ShouldContain("missing reference-list own,own", customMessage: rig.AllLogs());
    }

    /// <summary>
    /// East, west, north and optionally south (the extra owners Ignixa-profile stores) in registry order, each seeded with a
    /// complete witness set against every other.
    /// </summary>
    internal sealed class ThreeOwnerRig : IAsyncDisposable
    {
        private static readonly Dictionary<string, string> Aliases = new() { ["north"] = "n3x9", ["south"] = "s6v1" };

        private readonly Dictionary<string, LoopbackFhirServer> _extraServers = [];
        private readonly CancellationTokenSource _stop = new();
        private ServiceProvider? _services;
        private MultiShardHttpClient? _router;
        private Task? _run;

        private ThreeOwnerRig(string[] extras)
        {
            try
            {
                World = new ReferenceWitnessWorld(Owners.East, Owners.West);
                Owners.Override = World.Answer;
                foreach (string name in extras)
                {
                    var server = new LoopbackFhirServer();
                    _extraServers[name] = server;
                    var owner = new WitnessOwner(name, server, countWithSummary: true) { MetadataFixture = "east" };
                    server.Router = request => owner.Answer(request, beforeHead: null)?.KeepingAlive();
                    Extras[name] = owner;
                }

                WitnessOwner[] all = [World.East, World.West, .. extras.Select(name => Extras[name])];
                All = all;
                foreach (WitnessOwner owner in all)
                {
                    owner.AddPatient(ReferenceWitnessWorld.SharedId, ReferenceWitnessWorld.SharedFamily, "Ana");
                    owner.AddPatient($"{owner.Name}-p2", "Birch", "Cy");
                    owner.AddPatient($"{owner.Name}-p3", "Cedar", "Di");

                    // Two more, so every owner can witness a four-arm Patient _id list and still hold a Patient it leaves out.
                    owner.AddPatient($"{owner.Name}-p4", "Fir", "Gil");
                    owner.AddPatient($"{owner.Name}-p5", "Gum", "Hal");
                    owner.AddObservation($"{owner.Name}-rel", $"Patient/{ReferenceWitnessWorld.SharedId}", $"c-{owner.Name}-rel");
                    owner.AddObservation($"{owner.Name}-own", $"{owner.BaseUrl}/Patient/{ReferenceWitnessWorld.SharedId}", $"c-{owner.Name}-own");
                    foreach (WitnessOwner other in all.Where(other => other != owner))
                    {
                        owner.AddObservation($"{owner.Name}-for-{other.Name}", $"{other.BaseUrl}/Patient/{ReferenceWitnessWorld.SharedId}", $"c-{owner.Name}-for-{other.Name}");
                    }

                    owner.AddObservation($"{owner.Name}-ctl", $"Patient/{owner.Name}-p2", $"c-{owner.Name}-ctl");

                    // A third own Patient and another Patient of each other owner, so every source has lists of three to verify.
                    owner.AddObservation($"{owner.Name}-own3", $"Patient/{owner.Name}-p3", $"c-{owner.Name}-own3");
                    foreach (WitnessOwner other in all.Where(other => other != owner))
                    {
                        owner.AddObservation($"{owner.Name}-for-{other.Name}-p2", $"{other.BaseUrl}/Patient/{other.Name}-p2", $"c-{owner.Name}-for-{other.Name}-p2");
                    }

                    // Three of one other owner's Patients, so a list of three from a single other owner can be verified too.
                    WitnessOwner first = all.First(other => other != owner);
                    owner.AddObservation($"{owner.Name}-for-{first.Name}-p3", $"{first.BaseUrl}/Patient/{first.Name}-p3", $"c-{owner.Name}-for-{first.Name}-p3");

                    // Two more ids referenced under every owner's base, like the shared one, so every arm of every list can have
                    // a row naming the same id under another base that the list leaves out.
                    foreach (string id in new[] { "x2", "x3" })
                    {
                        owner.AddObservation($"{owner.Name}-{id}", $"Patient/{id}", $"c-{owner.Name}-{id}");
                        owner.AddObservation($"{owner.Name}-own-{id}", $"{owner.BaseUrl}/Patient/{id}", $"c-{owner.Name}-own-{id}");
                        foreach (WitnessOwner other in all.Where(other => other != owner))
                        {
                            owner.AddObservation($"{owner.Name}-{other.Name}-{id}", $"{other.BaseUrl}/Patient/{id}", $"c-{owner.Name}-{other.Name}-{id}");
                        }
                    }
                }
            }
            catch (Exception setup)
            {
                // No caller holds a rig whose constructor threw, so it releases what it had acquired.
                RigStart.ReleaseAfterFailedSetup(setup, [.. _extraServers.Values.Reverse(), Logs, Owners, _stop]);
                throw;
            }
        }

        public IReadOnlyList<WitnessOwner> All { get; }

        /// <summary>Gets every owner's loopback server, in registry order.</summary>
        public IEnumerable<LoopbackFhirServer> Servers => All.Select(owner => owner.Server);

        public Dictionary<string, WitnessOwner> Extras { get; } = [];

        public PrototypeOwners Owners { get; } = new();

        public ReferenceWitnessWorld World { get; }

        public WitnessOwner North => Extras["north"];

        /// <summary>Gets or sets the shard ids in the order the registry lists them; <see langword="null"/> lists east, west, then the extras.</summary>
        public string[]? RegistryOrder { get; set; }

        public CapturedLogs Logs { get; } = new();

        public MultiShardHttpClient Router => _router!;

        public ShardCapabilityRefresher Refresher { get; private set; } = null!;

        /// <summary>Gets whether <see cref="DisposeAsync"/> has completed: the refresh loop stopped and every server closed.</summary>
        public bool IsDisposed { get; private set; }

        /// <summary>Gets the refresh loop, once started.</summary>
        public Task? Run => _run;

        public static Task<ThreeOwnerRig> StartAsync(Action<ThreeOwnerRig>? arrange = null) => StartAsync(arrange, "north");

        /// <summary>Starts the rig with <paramref name="extras"/> (any of <c>north</c> and <c>south</c>) after east and west.</summary>
        public static Task<ThreeOwnerRig> StartAsync(Action<ThreeOwnerRig>? arrange, params string[] extras) =>
            StartAsync(arrange, CancellationToken.None, extras);

        /// <summary>
        /// Starts the rig with <paramref name="extras"/> after east and west, and returns it once every owner's first fetch
        /// published evidence. <paramref name="arrange"/> sees the rig before its refresh loop starts.
        /// </summary>
        public static async Task<ThreeOwnerRig> StartAsync(Action<ThreeOwnerRig>? arrange, CancellationToken cancellationToken, params string[] extras)
        {
            // Checked before the rig exists, since its owners' listeners open as it is built: a name given twice would
            // replace a live server with its namesake.
            if (extras.Distinct(StringComparer.Ordinal).Count() != extras.Length)
            {
                throw new ArgumentException("Each extra owner can be named only once.", nameof(extras));
            }

            var rig = new ThreeOwnerRig(extras);
            try
            {
                arrange?.Invoke(rig);
                ShardOptions[] extraOptions =
                [
                    .. extras.Select(name => new ShardOptions
                    {
                        Id = name,
                        Alias = Aliases[name],
                        BaseUrl = rig._extraServers[name].BaseUrl,
                        Profile = PrototypeBackendCatalog.Profiles[0].Name,
                        Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://synthetic.example" },
                    }),
                ];
                ShardOptions[] options = [.. rig.Owners.ShardOptions(), .. extraOptions];
                if (rig.RegistryOrder is { } order)
                {
                    options = [.. order.Select(id => options.Single(o => o.Id == id))];
                }

                ShardRegistry registry = ShardRegistry.Create(options, PrototypeBackendCatalog.Profiles);
                rig._router = PrototypeOwners.CreateRouter(registry, new SyntheticCredentials(), AdapterRig.Patience, 1L << 20, new ShardRequestLimits(8192, 8192));
                rig._services = new ServiceCollection()
                    .AddSingleton(registry)
                    .AddSingleton<IFederationSearchSpecification>(TestSpecifications.R4)
                    .AddSingleton<TimeProvider>(new ManualTimeProvider())
                    .AddLogging(logging => logging.AddProvider(rig.Logs))
                    .AddShardCapabilityRefresh((_, shard) => rig.Router.GetClient(shard))
                    .BuildServiceProvider();
                rig.Refresher = rig._services.GetRequiredService<ShardCapabilityRefresher>();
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

        public string AllLogs() => string.Join(Environment.NewLine, Logs.Entries.Select(e => e.Message));

        public string SingleWarning() => Logs.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem(AllLogs()).Message;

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
                if (_services is not null)
                {
                    await _services.DisposeAsync();
                }

                _router?.Dispose();
                Logs.Dispose();
                foreach (LoopbackFhirServer server in _extraServers.Values)
                {
                    await server.DisposeAsync();
                }

                await Owners.DisposeAsync();
                IsDisposed = true;
            }
        }
    }
}
