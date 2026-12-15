using System.Text;
using System.Text.Json;
using Ignixa.Federation.Shards.UnitTests.Http;

namespace Ignixa.Federation.Tests.Integration.Adapters;

/// <summary>
/// Two scripted FHIR stores behind the prototype owners that answer the reference-path admission and the stock host's
/// reference searches from data, not from a fixed wire script: east behaves like the pinned Ignixa build and west like the
/// pinned Microsoft FHIR Server, each serving the synthetic reference advertisement.
/// </summary>
/// <remarks>
/// <para>
/// Both stores follow the measured behavior table: a relative <c>subject=Patient/x</c> over-matches every stored spelling
/// that ends in <c>Patient/x</c>, the store's own absolute form matches only the two local spellings (relative and own
/// absolute), and another owner's absolute form matches exactly that stored spelling. They differ in the count dialect they
/// answer: east (Ignixa-like) counts only with <c>_summary=count&amp;_count=0</c>, west (Microsoft-like) with a bare
/// <c>_count=0</c>. Every search pages one row at a time through <c>next</c>, as the pinned profiles' <c>_count</c> ceiling of
/// one requires, and an unknown parameter is refused with 400 as strict handling does.
/// </para>
/// <para>
/// <see cref="Seed"/> stores the witness set: a Patient id both owners hold, five Patients on each owner (enough for a
/// four-arm Patient <c>_id</c> list and one it leaves out), and on each owner one Observation for each stored spelling
/// (relative, own absolute, the other owner's absolute) plus an unrelated control, each Observation with a code of its own.
/// Each <see cref="WitnessOwner"/> carries the switches that break one behavior at a time.
/// </para>
/// </remarks>
internal sealed class ReferenceWitnessWorld
{
    /// <summary>The Patient id both owners hold.</summary>
    public const string SharedId = "shared";

    /// <summary>The family name both shared Patients carry and no other Patient starts with.</summary>
    public const string SharedFamily = "Orchid";

    public ReferenceWitnessWorld(LoopbackFhirServer east, LoopbackFhirServer west)
    {
        East = new WitnessOwner("east", east, countWithSummary: true);
        West = new WitnessOwner("west", west, countWithSummary: false);
        East.Partner = West;
        West.Partner = East;
    }

    public WitnessOwner East { get; }

    public WitnessOwner West { get; }

    /// <summary>Gets or sets a hook that runs before every answer's head is sent; <see langword="null"/> runs none.</summary>
    public Func<WitnessOwner, RecordedRequest, Func<CancellationToken, Task>?>? BeforeHead { get; set; }

    /// <summary>
    /// Each mutation <see cref="Break"/> applies to a complete witness set, the probe that must refuse it, and the owners it
    /// names. Every one leaves the host cold; an incomplete witness set is not a mutation but the Patient-only fallback.
    /// </summary>
    public static IEnumerable<(string Mutation, string Probe, string Owner, string Other)> Mutations =>
    [
        ("own absolute leaks a foreign spelling", "ReferenceLookup", "west", "east"),
        ("own absolute misses the relative spelling", "ReferenceLookup", "east", "west"),
        ("reference OR drops an arm", "ReferenceLookup", "west", "east"),
        ("reference OR drops the third arm of a triple", "ReferenceLookup", "west", "east"),
        ("reference OR ignores the base for two of one foreign base", "ReferenceLookup", "west", "east"),
        ("reference OR merges arms sharing an id in a triple", "ReferenceLookup", "west", "east"),
        ("lookup returns a changed subject at the same version", "ReferenceLookup", "west", "east"),
        ("lookup returns a newer version with the same subject", "ReferenceLookup", "west", "east"),
        ("a non-string stored subject reference", "Inventory", "east", "none"),
        ("lookup returns a decimal at another precision", "ReferenceLookup", "west", "east"),
        ("an oversized Observation strict control page", "StrictHandling", "west", "east"),
        ("a versioned relative spelling the lookup misses", "ReferenceLookup", "east", "west"),
        ("an ambiguous stored spelling", "Inventory", "east", "none"),
        ("Observation strict probe answered 200", "StrictHandling", "east", "west"),
        ("Observation replay changes", "LastUpdatedReplay", "west", "east"),
        ("budget exhausted during reference verification", "Budget", "west", "east"),
        ("Patient inventory truncated around a complete witness set", "Budget", "west", "east"),
        ("Observation inventory cursor cycles", "Inventory", "west", "none"),
        ("Observation inventory cursor repeats at the row limit", "Inventory", "west", "none"),
        ("Observation inventory repeats a row", "Inventory", "west", "none"),
        ("Observation inventory page exceeds _count", "Inventory", "west", "none"),
        ("Observation inventory continuation is not a searchset", "Inventory", "west", "none"),
        ("undecodable stored subject", "Inventory", "east", "none"),
        ("token OR drops the first arm", "TokenAlternatives", "west", "east"),
        ("token OR drops the second arm", "TokenAlternatives", "west", "east"),
        ("token OR drops the third arm", "TokenAlternatives", "west", "east"),
        ("token OR drops only the fourth arm", "TokenAlternatives", "west", "east"),
        ("token OR honours one arm", "TokenAlternatives", "west", "east"),
        ("token OR honours two arms", "TokenAlternatives", "west", "east"),
        ("reverse-chain sub-query floods its source rows", "ReverseChain", "east", "west"),
        ("an include fetch after the token lists adds an unrequested Patient", "Include", "east", "west"),
        ("an include fetch after the token lists changes the Patient", "Include", "east", "west"),
        ("budget exhausted during token verification", "Budget", "west", "east"),
    ];

    /// <summary>The standard witness set on both owners.</summary>
    /// <param name="sharedFamily">The family name of both shared Patients.</param>
    public ReferenceWitnessWorld Seed(string sharedFamily = SharedFamily)
    {
        East.AddPatient(SharedId, sharedFamily, "Ana");
        East.AddPatient("ep2", "Birch", "Cy");
        East.AddPatient("ep3", "Cedar", "Di");
        East.AddPatient("ep4", "Fir", "Gil");
        East.AddPatient("ep5", "Gum", "Hal");
        West.AddPatient(SharedId, sharedFamily, "Bo");
        West.AddPatient("wp2", "Dune", "Ed");
        West.AddPatient("wp3", "Elm", "Fay");
        West.AddPatient("wp4", "Hazel", "Ike");
        West.AddPatient("wp5", "Ivy", "Jo");
        SeedObservations(East, West, "e");
        SeedObservations(West, East, "w");
        return this;
    }

    /// <summary>
    /// Both owners declare the Observation includes their pinned natives declare: east (Ignixa) <c>Observation:subject</c> and
    /// <c>Observation:*</c>, west (Microsoft FHIR Server) <c>*</c> and <c>Observation:subject</c>. Neither names the typed
    /// include; each declares the untyped one explicitly, beside a wildcard that is never evidence.
    /// </summary>
    public ReferenceWitnessWorld DeclareNativeIncludes()
    {
        East.ObservationIncludes = ["Observation:subject", "Observation:*"];
        West.ObservationIncludes = ["*", "Observation:subject"];
        return this;
    }

    /// <summary>The answer for one request, or <see langword="null"/> for a target neither store knows.</summary>
    /// <remarks>
    /// An answer without a hook keeps its connection alive, so the many small admission exchanges reuse connections rather
    /// than paying a TLS handshake each; that keeps the probes fast when the whole suite runs in parallel.
    /// </remarks>
    public ScriptedResponse? Answer(LoopbackFhirServer server, RecordedRequest request)
    {
        WitnessOwner owner = ReferenceEquals(server, East.Server) ? East : West;
        Func<CancellationToken, Task>? hook = BeforeHead?.Invoke(owner, request);
        ScriptedResponse? answer = owner.Answer(request, hook);
        return answer is not null && hook is null ? answer.KeepingAlive() : answer;
    }

    /// <summary>Breaks one witnessed behavior, by the name <see cref="Mutations"/> lists.</summary>
    public void Break(string mutation)
    {
        switch (mutation)
        {
            case "own absolute leaks a foreign spelling":
                West.OwnAbsoluteLeaksForeign = true;
                break;
            case "own absolute misses the relative spelling":
                East.OwnAbsoluteMissesRelative = true;
                break;
            case "reference OR drops an arm":
                West.DropsLaterReferenceArms = true;
                break;
            case "reference OR drops the third arm of a triple":
                West.DropsThirdReferenceArm = true;
                break;
            case "reference OR ignores the base for two of one foreign base":
                West.IgnoresTheBaseForTwoOfOneForeignBase = true;
                break;
            case "reference OR merges arms sharing an id in a triple":
                West.MergesArmsSharingAnIdInATriple = true;
                break;
            case "lookup returns a changed subject at the same version":
                West.ChangesLookupSubjects = true;
                break;
            case "lookup returns a newer version with the same subject":
                West.BumpsLookupVersions = true;
                break;
            case "a non-string stored subject reference":
                East.Observations.Add(new StoredObservation("e-num", null, ["c-e-num"], "2026-01-01T09:00:00Z") { RawSubject = "42" });
                break;
            case "lookup returns a decimal at another precision":
                West.RescalesLookupDecimals = true;
                break;
            case "an oversized Observation strict control page":
                West.OversizesStrictControl = true;
                break;
            case "a versioned relative spelling the lookup misses":
                East.AddObservation("e-ver", $"Patient/{SharedId}/_history/1", "c-e-ver");
                break;
            case "an ambiguous stored spelling":
                East.AddObservation("e-amb", $"Patient/{SharedId}?_x=1", "c-e-amb");
                break;
            case "Observation strict probe answered 200":
                East.ObservationIgnoresUnknownParameters = true;
                break;
            case "Observation replay changes":
                West.ReplayDiffers = true;
                break;
            case "budget exhausted during reference verification":
                West.EndlessReferenceLookups = true;
                break;
            case "Patient inventory truncated around a complete witness set":
                AddFillerPatients(West);
                break;
            case "Observation inventory cursor cycles":
                West.InventoryCursorRepeatsAt = 1;
                break;
            case "Observation inventory cursor repeats at the row limit":
                // An incomplete witness set, so stopping at the row limit would read as a truncation bound, not a contract failure.
                East.Observations.RemoveAll(o => o.Id == "e-rel");
                AddFillerObservations(West);
                West.InventoryCursorRepeatsAt = 64;
                break;
            case "Observation inventory repeats a row":
                West.InventoryRepeatsARow = true;
                break;
            case "Observation inventory page exceeds _count":
                West.InventoryPagesOversize = true;
                break;
            case "Observation inventory continuation is not a searchset":
                West.MalformsInventoryContinuations = true;
                break;
            case "undecodable stored subject":
                East.Observations.Add(new StoredObservation("e-bad", null, ["c-e-bad"], "2026-01-01T00:00:59Z") { RawSubject = "\"\\uD800\"" });
                break;
            case "token OR drops the first arm":
                West.DropsTokenArm = 1;
                break;
            case "token OR drops the second arm":
                West.DropsTokenArm = 2;
                break;
            case "token OR drops the third arm":
                West.DropsTokenArm = 3;
                break;
            case "token OR drops only the fourth arm":
                West.DropsTokenArm = 4;
                break;
            case "token OR honours one arm":
                West.HonoursTokenArms = 1;
                break;
            case "token OR honours two arms":
                West.HonoursTokenArms = 2;
                break;
            case "reverse-chain sub-query floods its source rows":
                // East's reverse-chain terminal is e-for, within the bound; west's answer to it passes the source-row limit.
                West.FloodsIdSearchFor = "e-for";
                break;
            case "an include fetch after the token lists adds an unrequested Patient":
                West.AddsAPatientAfterTokenLists = true;
                break;
            case "an include fetch after the token lists changes the Patient":
                West.ChangesThePatientAfterTokenLists = true;
                break;
            case "budget exhausted during token verification":
                West.EndlessPatientIdLists = true;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation), mutation, "Unknown mutation.");
        }
    }

    /// <summary>Adds more Patients than one bounded inventory reads, after the ones already stored.</summary>
    public static void AddFillerPatients(WitnessOwner owner)
    {
        for (int i = 0; i < 70; i++)
        {
            owner.AddPatient($"filler-{i:00}", "Zed", "Zoe");
        }
    }

    /// <summary>Adds more Observations than one bounded inventory reads, after the ones already stored.</summary>
    public static void AddFillerObservations(WitnessOwner owner)
    {
        for (int i = 0; i < 70; i++)
        {
            owner.AddObservation($"filler-{i:00}", null, "c-filler");
        }
    }

    private static void SeedObservations(WitnessOwner owner, WitnessOwner other, string prefix)
    {
        owner.AddObservation($"{prefix}-rel", $"Patient/{SharedId}", $"c-{prefix}-rel");
        owner.AddObservation($"{prefix}-own", $"{owner.BaseUrl}/Patient/{SharedId}", $"c-{prefix}-own");
        owner.AddObservation($"{prefix}-for", $"{other.BaseUrl}/Patient/{SharedId}", $"c-{prefix}-for");
        owner.AddObservation($"{prefix}-ctl", $"Patient/{owner.Patients[1].Id}", $"c-{prefix}-ctl");

        // A third own Patient and two more of the other owner's, each referenced here, so every source can be sent an
        // own-only, a mixed and an all-foreign list of three whose every arm has a row of its own.
        owner.AddObservation($"{prefix}-own3", $"Patient/{owner.Patients[2].Id}", $"c-{prefix}-own3");
        owner.AddObservation($"{prefix}-for2", $"{other.BaseUrl}/Patient/{other.Patients[1].Id}", $"c-{prefix}-for2");
        owner.AddObservation($"{prefix}-for3", $"{other.BaseUrl}/Patient/{other.Patients[2].Id}", $"c-{prefix}-for3");

        // Two more ids referenced under both bases, like the shared one, in both own spellings, so a list's every arm can have
        // a positive in every spelling its lookup must match and a row naming the same id under another base that the list
        // leaves out: a backend that ignores the base, or one spelling, then returns another set.
        foreach (string id in new[] { "x2", "x3" })
        {
            owner.AddObservation($"{prefix}-{id}", $"Patient/{id}", $"c-{prefix}-{id}");
            owner.AddObservation($"{prefix}-o{id}", $"{owner.BaseUrl}/Patient/{id}", $"c-{prefix}-o{id}");
            owner.AddObservation($"{prefix}-f{id}", $"{other.BaseUrl}/Patient/{id}", $"c-{prefix}-f{id}");
        }
    }
}

/// <summary>One scripted store: its Patients and Observations, and the switches that break one behavior.</summary>
internal sealed class WitnessOwner
{
    private readonly bool _countWithSummary;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Continuation> _continuations = [];
    private int _unfilteredObservationSearches;
    private int _projectedPatientSearches;
    private int _tokenListsJustEnded;
    private int _sortedRedemptions;
    private int _nextToken;
    private int _clock;

    public WitnessOwner(string name, LoopbackFhirServer server, bool countWithSummary)
    {
        Name = name;
        Server = server;
        _countWithSummary = countWithSummary;
    }

    public string Name { get; }

    /// <summary>Gets or sets which owner's metadata fixture this store serves; its own name by default.</summary>
    public string? MetadataFixture { get; set; }

    private string MetadataName => MetadataFixture ?? Name;

    public LoopbackFhirServer Server { get; }

    public string BaseUrl => Server.BaseUrl;

    /// <summary>Gets or sets the other owner.</summary>
    public WitnessOwner? Partner { get; set; }

    public List<StoredPatient> Patients { get; } = [];

    public List<StoredObservation> Observations { get; } = [];

    /// <summary>Gets or sets whether the own absolute form also matches another owner's absolute spelling of the same id.</summary>
    public bool OwnAbsoluteLeaksForeign { get; set; }

    /// <summary>Gets or sets whether the own absolute form fails to match a relative stored spelling.</summary>
    public bool OwnAbsoluteMissesRelative { get; set; }

    /// <summary>Gets or sets whether a <c>subject</c> OR list is answered for its first alternative only.</summary>
    public bool DropsLaterReferenceArms { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list whose alternatives all name other owners' Patients is answered for its first
    /// alternative only, while any list with an own-side alternative is answered in full.
    /// </summary>
    public bool DropsLaterArmsWhenAllForeign { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list of three or more alternatives is answered for its first two only, while
    /// singleton and pair lists are answered in full.
    /// </summary>
    public bool DropsThirdReferenceArm { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list naming Patients under three or more different bases is answered for its
    /// first two alternatives only; any list under fewer bases is answered in full.
    /// </summary>
    public bool DropsAnArmAcrossThreeBases { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list of three alternatives naming one bare id under three different bases, none
    /// of them this store's own, is answered for its first two alternatives only; any other list is answered in full.
    /// </summary>
    public bool DropsAnArmWhenThreeForeignBasesShareAnId { get; set; }

    /// <summary>
    /// Gets or sets whether a reference OR list whose subject lookups page forever, each page empty with a fresh next link, so
    /// a reader that follows them stops only at a run ceiling: the send ceiling, as an empty page charges no rows.
    /// </summary>
    public bool EmptyEndlessReferenceLookups { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list of exactly two alternatives under one other owner's base is matched by
    /// id alone, ignoring the base, so it also returns rows naming those ids under any other base; any other list is exact.
    /// </summary>
    public bool IgnoresTheBaseForTwoOfOneForeignBase { get; set; }

    /// <summary>
    /// Gets or sets one other owner's base under which a <c>subject</c> OR list of exactly two alternatives, both under that
    /// base, is matched by id alone; lists under any other base, or of another length, are exact. <see langword="null"/>
    /// matches every list exactly.
    /// </summary>
    public string? IgnoresTheBaseForTwoUnderThisBase { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list of exactly two alternatives under one other owner's base also matches this
    /// store's own rows naming the same ids (relative or own absolute); every other list is exact.
    /// </summary>
    public bool AddsOwnMatchesForTwoOfOneForeignBase { get; set; }

    /// <summary>
    /// Gets or sets whether, in a <c>subject</c> OR list of three alternatives, an id named under two or more other owners'
    /// bases is matched by id alone, under any base; every other alternative, and every other list, is exact.
    /// </summary>
    public bool IgnoresTheBaseForAnIdForeignBasesShareInATriple { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list of exactly three alternatives, each naming the shared id, is answered for
    /// its first alternative only; any other list is exact.
    /// </summary>
    public bool DropsArmsOfASharedTriple { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list of exactly three alternatives, each naming the shared id, pages forever;
    /// any other list is answered normally.
    /// </summary>
    public bool PagesForeverOnASharedTriple { get; set; }

    /// <summary>
    /// Gets or sets whether a reference OR list of exactly three alternatives keeps only the first alternative of each bare id:
    /// a triple naming one id under two bases answers for one of them. Lists of other lengths are answered in full.
    /// </summary>
    public bool MergesArmsSharingAnIdInATriple { get; set; }

    /// <summary>
    /// Gets or sets whether a Patient search projected with <c>_elements</c> also returns one Patient the same search without
    /// the projection does not: the id-only witness search finds another key set than the ordinary one.
    /// </summary>
    public bool ProjectedPatientSearchAddsAPatient { get; set; }

    /// <summary>
    /// Gets or sets whether only the first filtered Patient search projected with <c>_elements</c> also returns one Patient the
    /// same search without the projection does not; every later one is answered correctly.
    /// </summary>
    public bool FirstProjectedPatientSearchAddsAPatient { get; set; }

    /// <summary>
    /// Gets or sets the 1-based position of the arm a token OR list (<c>_id</c> or <c>code</c>, two or more alternatives) loses:
    /// a list long enough to have it is answered without it, shorter lists and single values are exact. <see langword="null"/>
    /// drops none.
    /// </summary>
    public int? DropsTokenArm { get; set; }

    /// <summary>
    /// Gets or sets how many leading arms of a token OR list (<c>_id</c> or <c>code</c>) are answered; the rest are ignored.
    /// <see langword="null"/> answers every arm.
    /// </summary>
    public int? HonoursTokenArms { get; set; }

    /// <summary>
    /// Gets or sets an Observation id whose single-value <c>_id</c> search also returns 70 unstored rows, more than a reverse
    /// chain's source-row limit, as the reverse-chain sub-query for it does; <see langword="null"/> floods none.
    /// </summary>
    public string? FloodsIdSearchFor { get; set; }

    /// <summary>
    /// Gets or sets whether the first single-value Patient <c>_id</c> search answered after this store has served a Patient
    /// <c>_id</c> list of four alternatives also returns one Patient it was not asked for. The four-arm control is the token
    /// stage's last Patient list and its single-value searches come before it; the include probe's fetch comes next, so it
    /// alone sees the break. The reverse chain's later fetch is the same request byte for byte and is answered correctly.
    /// </summary>
    public bool AddsAPatientAfterTokenLists { get; set; }

    /// <summary>
    /// Gets or sets whether the first single-value Patient <c>_id</c> search answered after this store has served a Patient
    /// <c>_id</c> list of four alternatives returns the right Patient at the same version with another given name; as with
    /// <see cref="AddsAPatientAfterTokenLists"/>, only the include probe's fetch sees it.
    /// </summary>
    public bool ChangesThePatientAfterTokenLists { get; set; }

    /// <summary>
    /// Gets or sets whether a Patient <c>_id</c> search of two or more alternatives pages forever, one new Patient per page.
    /// Only the token stage sends such a list, so the run's budget runs out there, after every witness is found.
    /// </summary>
    public bool EndlessPatientIdLists { get; set; }

    /// <summary>
    /// Gets or sets whether an unfiltered, unsorted Patient search (the reference inventory) returns only the shared Patient,
    /// while the sorted search the replay probe sends still sees every Patient.
    /// </summary>
    public bool UnsortedPatientSearchShowsOnlyTheSharedPatient { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list of exactly three alternatives never matches a stored relative reference;
    /// every other list, and every absolute spelling, is matched as usual.
    /// </summary>
    public bool DropsRelativeMatchesInTriples { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> OR list of exactly three alternatives, all under one other owner's base, also
    /// matches this store's own rows that name the same ids by a relative reference; every other list is exact.
    /// </summary>
    public bool AddsLocalRelativeMatchesToAllForeignTriples { get; set; }

    /// <summary>
    /// Gets or sets whether, in a <c>subject</c> OR list of three alternatives whose first names this store's own Patient, whose
    /// second names another owner's, and whose third names the first's id under that other base (own=F1,F1 with the shared-id
    /// partner third), a stored relative reference never matches; the same list with the
    /// shared-id partner second, and every other list, is matched as usual.
    /// </summary>
    public bool DropsOwnRelativeWhenTheSharedPartnerIsThird { get; set; }

    /// <summary>
    /// Gets or sets the id of a stored Patient every <c>name</c> search also returns, whatever its names, as a backend whose
    /// name matching is wider than its stored names suggest; <see langword="null"/> for none.
    /// </summary>
    public string? NameSearchAlsoReturns { get; set; }

    /// <summary>
    /// Gets or sets whether a Patient search ignores its <c>name</c> filter, ordinary and projected alike, so it returns every
    /// Patient its other filters match.
    /// </summary>
    public bool NameSearchIgnoresTheFilter { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>subject</c> lookup returns the right rows, at the same version, with a subject that names the
    /// other owner's shared Patient: every key and version is right, the body is not.
    /// </summary>
    public bool ChangesLookupSubjects { get; set; }

    /// <summary>Gets or sets whether a <c>subject</c> lookup returns the right rows, with the same subject, as a newer version.</summary>
    public bool BumpsLookupVersions { get; set; }

    /// <summary>
    /// Gets or sets whether the second unfiltered Observation search (the strict probe's positive control, after the inventory)
    /// returns two rows on its first page despite <c>_count=1</c>.
    /// </summary>
    public bool OversizesStrictControl { get; set; }

    /// <summary>Gets or sets whether redeeming a sorted Observation cursor returns an empty page.</summary>
    public bool EmptiesSortedRedemptions { get; set; }

    /// <summary>
    /// Gets or sets whether every filtered search writes its rows as another serializer might: members reordered, whitespace
    /// and escaped characters, the same resource.
    /// </summary>
    public bool ReformatsFilteredBodies { get; set; }

    /// <summary>Gets or sets whether a <c>subject</c> lookup returns the stored quantity at another decimal precision.</summary>
    public bool RescalesLookupDecimals { get; set; }

    /// <summary>Gets how many times a sorted Observation cursor was redeemed.</summary>
    public int SortedRedemptions => Volatile.Read(ref _sortedRedemptions);

    /// <summary>Gets or sets whether an unknown Observation parameter is ignored instead of refused (no strict handling there).</summary>
    public bool ObservationIgnoresUnknownParameters { get; set; }

    /// <summary>Gets or sets whether redeeming a sorted Observation cursor again returns a changed resource.</summary>
    public bool ReplayDiffers { get; set; }

    /// <summary>Gets or sets whether an Observation search by <c>subject</c> never ends (the inventory still does).</summary>
    public bool EndlessReferenceLookups { get; set; }

    /// <summary>
    /// Gets or sets the row offset at which the unfiltered Observation inventory hands out its first cursor target again, while
    /// still serving distinct rows; zero never repeats.
    /// </summary>
    public int InventoryCursorRepeatsAt { get; set; }

    /// <summary>Gets or sets whether the unfiltered Observation inventory serves its first row again on the second page.</summary>
    public bool InventoryRepeatsARow { get; set; }

    /// <summary>Gets or sets whether the unfiltered Observation inventory's first page holds two rows despite <c>_count=1</c>.</summary>
    public bool InventoryPagesOversize { get; set; }

    /// <summary>
    /// Gets or sets whether the unfiltered Observation inventory's first page holds 4,100 rows despite <c>_count=1</c>: more
    /// than a page may hold and more than a reference certification run may read in total.
    /// </summary>
    public bool FloodsInventoryFirstPage { get; set; }

    /// <summary>Gets or sets whether every redemption of the unfiltered Observation inventory answers a body that is not a searchset.</summary>
    public bool MalformsInventoryContinuations { get; set; }

    /// <summary>Gets or sets whether metadata is the reduced Patient-only capture instead of the reference advertisement.</summary>
    public bool ReducedMetadata { get; set; }

    /// <summary>
    /// Gets or sets the Observation <c>searchInclude</c> values the reference advertisement declares, in order, in place of the
    /// fixture's; <see langword="null"/> keeps the fixture's (east both the untyped and typed subject, west only the typed).
    /// </summary>
    public IReadOnlyList<string>? ObservationIncludes { get; set; }

    public void AddPatient(string id, string family, string given) => Patients.Add(new StoredPatient(id, family, given, Tick()));

    public void AddObservation(string id, string? subject, params string[] codes) => Observations.Add(new StoredObservation(id, subject, codes, Tick()));

    public ScriptedResponse? Answer(RecordedRequest request, Func<CancellationToken, Task>? beforeHead)
    {
        string target = request.Target;
        if (!target.StartsWith("/fhir/", StringComparison.Ordinal) || request.Method != "GET")
        {
            return null;
        }

        string path = target["/fhir/".Length..];
        int question = path.IndexOf('?', StringComparison.Ordinal);
        string resourcePath = question < 0 ? path : path[..question];
        string query = question < 0 ? string.Empty : path[(question + 1)..];
        if (resourcePath == "metadata")
        {
            string metadata = PrototypeOwners.Metadata(ReducedMetadata ? MetadataName : $"{MetadataName}-reference");
            if (ObservationIncludes is { } includes)
            {
                metadata = DeclareObservationIncludes(metadata, includes);
            }

            return ScriptedResponse.Json(metadata, beforeHead);
        }

        string[] segments = resourcePath.Split('/');
        return segments switch
        {
            ["Patient", string id] => Read(Patients.FirstOrDefault(p => p.Id == id)?.Json(), beforeHead),
            ["Observation", string id] => Read(Observations.FirstOrDefault(o => o.Id == id)?.Json(), beforeHead),
            ["Patient" or "Observation"] => Search(segments[0], query, target, beforeHead),
            _ => null,
        };
    }

    private static ScriptedResponse Read(string? json, Func<CancellationToken, Task>? beforeHead) =>
        json is null ? ScriptedResponse.Status(404) : ScriptedResponse.Json(json, beforeHead);

    // Replaces the Observation searchInclude array of either reference fixture, failing loudly when neither is present (the
    // reduced capture, or a fixture whose formatting changed) rather than serving the fixture's own declaration unnoticed.
    private static string DeclareObservationIncludes(string metadata, IReadOnlyList<string> includes)
    {
        const string east = "\"searchInclude\": [\"Observation:subject\", \"Observation:subject:Patient\"]";
        const string west = "\"searchInclude\": [\"Observation:subject:Patient\"]";
        string fixture = metadata.Contains(east, StringComparison.Ordinal) ? east
            : metadata.Contains(west, StringComparison.Ordinal) ? west
            : throw new InvalidOperationException("The metadata fixture has no known Observation searchInclude array to replace.");
        return metadata.Replace(fixture, $"\"searchInclude\": [{string.Join(", ", includes.Select(i => $"\"{i}\""))}]", StringComparison.Ordinal);
    }

    private static List<(string Key, string Value)> Pairs(string query) =>
        [.. query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair =>
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            return equals < 0
                ? (Uri.UnescapeDataString(pair), string.Empty)
                : (Uri.UnescapeDataString(pair[..equals]), Uri.UnescapeDataString(pair[(equals + 1)..]));
        })];

    // FHIR OR alternatives: split on unescaped commas and undo the escapes.
    private static List<string> Alternatives(string value)
    {
        var alternatives = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                current.Append(value[++i]);
            }
            else if (value[i] == ',')
            {
                alternatives.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(value[i]);
            }
        }

        alternatives.Add(current.ToString());
        return alternatives;
    }

    private string Tick()
    {
        int tick = Interlocked.Increment(ref _clock);
        return $"2026-01-01T{tick / 3600:00}:{tick / 60 % 60:00}:{tick % 60:00}Z";
    }

    private ScriptedResponse Search(string type, string query, string target, Func<CancellationToken, Task>? beforeHead)
    {
        List<(string Key, string Value)> pairs = Pairs(query);
        if (pairs is [("ct", string token)])
        {
            return Continue(token, beforeHead);
        }

        int pageSize = 1;
        bool sorted = false;
        bool summaryCount = false;
        var filters = new List<(string Key, string Value)>();
        foreach ((string key, string value) in pairs)
        {
            switch (key)
            {
                case "_count":
                    pageSize = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "_sort" when value == "_lastUpdated":
                    sorted = true;
                    break;
                case "_summary" when value == "count":
                    summaryCount = true;
                    break;
                case "_elements":
                    break;
                case "_id" or "name" or "given" or "family" when type == "Patient":
                case "_id" or "code" or "subject" when type == "Observation":
                    filters.Add((key, value));
                    break;
                default:
                    if (!(ObservationIgnoresUnknownParameters && type == "Observation"))
                    {
                        return ScriptedResponse.Status(400, beforeHead: beforeHead);
                    }

                    break;
            }
        }

        string self = BaseUrl + target["/fhir".Length..];
        List<string> rows;
        bool subjectLookup = filters.Any(f => f.Key == "subject");
        bool sharedTriple = filters.FirstOrDefault(f => f.Key == "subject").Value is { } searched
            && Alternatives(searched) is { Count: 3 } triple && triple.All(a => IdOf(a) == ReferenceWitnessWorld.SharedId);
        bool endless = type == "Observation" && subjectLookup && pageSize > 0
            && (EndlessReferenceLookups || EmptyEndlessReferenceLookups || (PagesForeverOnASharedTriple && sharedTriple));
        List<string>? patientIds = type == "Patient" && filters.FirstOrDefault(f => f.Key == "_id").Value is { } idList ? Alternatives(idList) : null;
        endless |= EndlessPatientIdLists && patientIds is { Count: >= 2 } && pageSize > 0;
        bool firstAfterTokenLists = patientIds is { Count: 1 } && Interlocked.CompareExchange(ref _tokenListsJustEnded, 0, 1) == 1;
        if (patientIds is { Count: >= 4 })
        {
            Volatile.Write(ref _tokenListsJustEnded, 1);
        }

        bool reformat = ReformatsFilteredBodies && filters.Count > 0;
        if (type == "Patient")
        {
            IEnumerable<StoredPatient> patients = Patients.Where(p => filters.All(f =>
                (NameSearchIgnoresTheFilter && f.Key == "name") || p.Matches(f.Key, TokenArms(f.Key, Alternatives(f.Value)))));
            if (NameSearchAlsoReturns is { } extra && filters.Any(f => f.Key == "name"))
            {
                patients = patients.Concat(Patients.Where(p => p.Id == extra && !patients.Contains(p))).ToList();
            }

            if (UnsortedPatientSearchShowsOnlyTheSharedPatient && filters.Count == 0 && !sorted)
            {
                patients = patients.Where(p => p.Id == ReferenceWitnessWorld.SharedId);
            }

            bool projected = pairs.Any(p => p.Key == "_elements") && filters.Count > 0;
            if (projected && (ProjectedPatientSearchAddsAPatient || (FirstProjectedPatientSearchAddsAPatient && Interlocked.Increment(ref _projectedPatientSearches) == 1)))
            {
                patients = patients.Concat(Patients.Where(p => !patients.Contains(p)).Take(1)).ToList();
            }

            if (firstAfterTokenLists && AddsAPatientAfterTokenLists)
            {
                patients = patients.Concat(Patients.Where(p => !patients.Contains(p)).Take(1)).ToList();
            }

            if (firstAfterTokenLists && ChangesThePatientAfterTokenLists)
            {
                patients = patients.Select(p => p with { Given = p.Given + "x" }).ToList();
            }

            rows = [.. (sorted ? patients.OrderBy(p => p.LastUpdated, StringComparer.Ordinal) : patients)
                .Select(p => p.Json(reformat))];
        }
        else
        {
            IEnumerable<StoredObservation> observations = Observations.Where(o => filters.All(f => Matches(o, f.Key, f.Value)));
            if (ChangesLookupSubjects && subjectLookup)
            {
                observations = observations.Select(o => o with { Subject = $"{Partner!.BaseUrl}/Patient/{ReferenceWitnessWorld.SharedId}" });
            }

            if (BumpsLookupVersions && subjectLookup)
            {
                observations = observations.Select(o => o with { Version = "2" });
            }

            if (RescalesLookupDecimals && subjectLookup)
            {
                observations = observations.Select(o => o with { Quantity = "1.5" });
            }

            rows = [.. (sorted ? observations.OrderBy(o => o.LastUpdated, StringComparer.Ordinal) : observations).Select(o => o.Json(reformat))];
            if (FloodsIdSearchFor is { } flooded && filters is [("_id", string single)] && single == flooded)
            {
                rows.AddRange(Enumerable.Range(0, 70).Select(i => $$"""{"resourceType":"Observation","id":"flood-{{i}}","status":"final"}"""));
            }
        }

        if (pageSize == 0)
        {
            // Each store counts only in its own dialect; another dialect gets a page without a total.
            bool answers = _countWithSummary ? summaryCount : !summaryCount;
            long? total = answers ? rows.Count : null;
            return ScriptedResponse.Json(Searchsets.Page(self, null, total), beforeHead);
        }

        // Every admission attempt reads the inventory first and then the strict control, both this search: the control is
        // every second one, so the mutation recurs on every retry rather than racing it.
        bool inventory = type == "Observation" && filters.Count == 0 && !sorted;
        if (inventory && pageSize > 0 && FloodsInventoryFirstPage)
        {
            return ScriptedResponse.Json(
                Searchsets.Page(self, null, null, [.. Enumerable.Range(0, 4100).Select(i => Searchsets.Entry($"{{\"resourceType\":\"Observation\",\"id\":\"flood-{i}\"}}"))]),
                beforeHead);
        }

        if (inventory && pageSize > 0 && OversizesStrictControl && Interlocked.Increment(ref _unfilteredObservationSearches) % 2 == 0)
        {
            return ScriptedResponse.Json(Searchsets.Page(self, null, null, [.. rows.Take(2).Select(row => Searchsets.Entry(row))]), beforeHead);
        }

        return Page(self, new Continuation(type, rows, 0, pageSize, sorted && type == "Observation", endless, inventory), beforeHead);
    }

    private bool Matches(StoredObservation observation, string key, string value)
    {
        List<string> alternatives = Alternatives(value);
        bool allForeign = alternatives.All(a => a.Contains("://", StringComparison.Ordinal) && !a.StartsWith(BaseUrl + "/", StringComparison.Ordinal));
        bool dropsReferenceArms = DropsLaterReferenceArms || (DropsLaterArmsWhenAllForeign && allForeign)
            || (DropsArmsOfASharedTriple && alternatives.Count == 3 && alternatives.All(a => IdOf(a) == ReferenceWitnessWorld.SharedId));
        string[] bases = [.. alternatives.Select(a => a.Contains("/Patient/", StringComparison.Ordinal) ? a[..a.IndexOf("/Patient/", StringComparison.Ordinal)] : string.Empty)
            .Distinct(StringComparer.Ordinal)];
        bool threeBases = bases.Length >= 3;
        bool threeForeignBases = threeBases && !bases.Contains(BaseUrl, StringComparer.Ordinal);
        IEnumerable<string> answered = dropsReferenceArms ? alternatives.Take(1)
            : DropsThirdReferenceArm || (DropsAnArmAcrossThreeBases && threeBases) || (DropsAnArmWhenThreeForeignBasesShareAnId && threeForeignBases && alternatives.Count == 3 && alternatives.Select(IdOf).Distinct(StringComparer.Ordinal).Count() == 1)
                ? alternatives.Take(2)
            : alternatives;
        if (MergesArmsSharingAnIdInATriple && alternatives.Count == 3)
        {
            answered = answered.DistinctBy(IdOf, StringComparer.Ordinal);
        }

        bool idOnly = (IgnoresTheBaseForTwoOfOneForeignBase && alternatives.Count == 2 && bases is [{ } onlyBase]
                && onlyBase.Length > 0 && onlyBase != BaseUrl)
            || (IgnoresTheBaseForTwoUnderThisBase is { } scoped && alternatives.Count == 2 && bases is [{ } single] && single == scoped);
        HashSet<string?> sharedForeign = IgnoresTheBaseForAnIdForeignBasesShareInATriple && alternatives.Count == 3
            ? [.. alternatives.Where(a => a.Contains("://", StringComparison.Ordinal) && !a.StartsWith(BaseUrl + "/", StringComparison.Ordinal))
                .GroupBy(IdOf, StringComparer.Ordinal).Where(id => id.Count() >= 2).Select(id => id.Key)]
            : [];
        bool addsOwn = AddsOwnMatchesForTwoOfOneForeignBase && alternatives.Count == 2 && bases is [{ Length: > 0 } foreignBase] && foreignBase != BaseUrl;
        return key switch
        {
            "_id" => TokenArms(key, alternatives).Contains(observation.Id),
            _ when AddsLocalRelativeMatchesToAllForeignTriples && alternatives.Count == 3 && bases is [{ Length: > 0 } tripleBase] && tripleBase != BaseUrl
                && alternatives.Any(searched => observation.Subject == $"Patient/{IdOf(searched)}") => true,
            _ when addsOwn && alternatives.Any(searched => observation.Subject == $"Patient/{IdOf(searched)}" || observation.Subject == $"{BaseUrl}/Patient/{IdOf(searched)}") => true,
            "code" => TokenArms(key, alternatives).Any(observation.Codes.Contains),
            _ when idOnly => answered.Any(searched => IdOf(observation.Subject) is { } stored && stored == IdOf(searched)),
            _ when DropsRelativeMatchesInTriples && alternatives.Count == 3 && observation.Subject is { } stored && !stored.Contains("://", StringComparison.Ordinal) => false,
            _ when DropsOwnRelativeWhenTheSharedPartnerIsThird && alternatives is [{ } first, { } second, { } third] && first.StartsWith(BaseUrl + "/", StringComparison.Ordinal) && !second.StartsWith(BaseUrl + "/", StringComparison.Ordinal)
                && !third.StartsWith(BaseUrl + "/", StringComparison.Ordinal) && IdOf(first) == IdOf(third)
                && observation.Subject is { } local && !local.Contains("://", StringComparison.Ordinal) => false,
            _ => answered.Any(searched => SubjectMatches(observation.Subject, searched)
                || (sharedForeign.Contains(IdOf(searched)) && IdOf(observation.Subject) == IdOf(searched))),
        };
    }

    // The token alternatives this store answers: without its dropped arm, and only its honoured leading arms.
    private List<string> TokenArms(string key, List<string> alternatives)
    {
        if (key is not ("_id" or "code") || alternatives.Count < 2)
        {
            return alternatives;
        }

        List<string> answered = DropsTokenArm is { } arm && alternatives.Count >= arm ? [.. alternatives.Where((_, i) => i != arm - 1)] : alternatives;
        return HonoursTokenArms is { } honoured ? [.. answered.Take(honoured)] : answered;
    }

    // The Patient id a stored or searched reference names, whatever its base.
    private static string? IdOf(string? reference) =>
        reference is not null && reference.LastIndexOf("Patient/", StringComparison.Ordinal) is int at and >= 0 ? reference[(at + "Patient/".Length)..] : null;

    // The measured table: relative over-matches, own absolute is local-only, another owner's absolute is exact.
    private bool SubjectMatches(string? stored, string searched)
    {
        if (stored is null)
        {
            return false;
        }

        if (!searched.Contains("://", StringComparison.Ordinal))
        {
            return stored == searched || stored.EndsWith("/" + searched, StringComparison.Ordinal);
        }

        string ownPrefix = BaseUrl + "/";
        if (!searched.StartsWith(ownPrefix, StringComparison.Ordinal))
        {
            return stored == searched;
        }

        string relative = searched[ownPrefix.Length..];
        return stored == searched
            || (stored == relative && !OwnAbsoluteMissesRelative)
            || (OwnAbsoluteLeaksForeign && stored.EndsWith("/" + relative, StringComparison.Ordinal));
    }

    private ScriptedResponse Continue(string token, Func<CancellationToken, Task>? beforeHead)
    {
        Continuation? continuation;
        int redemptions;
        lock (_gate)
        {
            if (!_continuations.TryGetValue(token, out continuation))
            {
                return ScriptedResponse.Status(410, beforeHead: beforeHead);
            }

            redemptions = ++continuation.Redemptions;
        }

        if (continuation.Sorted)
        {
            Interlocked.Increment(ref _sortedRedemptions);
            if (EmptiesSortedRedemptions)
            {
                return ScriptedResponse.Json(Searchsets.Page(null), beforeHead);
            }
        }

        if (continuation.Inventory && MalformsInventoryContinuations)
        {
            return ScriptedResponse.Json("{\"resourceType\":\"OperationOutcome\",\"issue\":[]}", beforeHead);
        }

        return Page(null, continuation, beforeHead, changed: ReplayDiffers && continuation.Sorted && redemptions > 1);
    }

    private ScriptedResponse Page(string? self, Continuation continuation, Func<CancellationToken, Task>? beforeHead, bool changed = false)
    {
        List<string> page;
        bool more;
        int advance = continuation.PageSize;
        if (continuation.Endless && EmptyEndlessReferenceLookups)
        {
            page = [];
            more = true;
        }
        else if (continuation.Endless)
        {
            string row = continuation.Type == "Patient"
                ? new StoredPatient($"endless-{continuation.Offset}", "Zed", "Zoe", "2026-01-01T00:00:00Z").Json()
                : new StoredObservation($"endless-{continuation.Offset}", null, ["c-endless"], "2026-01-01T00:00:00Z").Json();
            page = [Searchsets.Entry(row)];
            more = true;
        }
        else
        {
            int take = continuation.PageSize;
            if (continuation.Inventory && InventoryPagesOversize && continuation.Offset == 0)
            {
                take = continuation.PageSize + 1;
                advance = take;
            }

            if (continuation.Inventory && InventoryRepeatsARow && continuation.Offset == 0)
            {
                advance = 0;
            }

            page = [.. continuation.Rows.Skip(continuation.Offset).Take(take)
                .Select(row => Searchsets.Entry(changed ? row.Replace("\"versionId\":\"1\"", "\"versionId\":\"2\"", StringComparison.Ordinal) : row))];
            more = continuation.Offset + take < continuation.Rows.Count;
        }

        string? next = null;
        if (more)
        {
            lock (_gate)
            {
                int offset = continuation.Offset + advance;
                string token = $"{Name}{++_nextToken}";
                string? chainFirst = continuation.FirstToken;
                if (continuation.Inventory && InventoryCursorRepeatsAt > 0)
                {
                    // The cursor target repeats once this inventory chain reaches the configured offset; the rows behind it
                    // stay distinct. The first token is this chain's own, so every attempt's inventory repeats its own cursor.
                    chainFirst ??= token;
                    token = offset >= InventoryCursorRepeatsAt ? chainFirst : token;
                }

                _continuations[token] = continuation with { Offset = offset, Redemptions = 0, FirstToken = chainFirst };
                next = $"{BaseUrl}/{continuation.Type}?ct={token}";
            }
        }

        return ScriptedResponse.Json(Searchsets.Page(self, next, null, [.. page]), beforeHead);
    }

    private sealed record Continuation(string Type, List<string> Rows, int Offset, int PageSize, bool Sorted, bool Endless, bool Inventory)
    {
        public int Redemptions { get; set; }

        /// <summary>Gets the first cursor token this continuation chain handed out, or <see langword="null"/> before it handed one out.</summary>
        public string? FirstToken { get; init; }
    }
}

/// <summary>One stored Patient.</summary>
internal sealed record StoredPatient(string Id, string Family, string Given, string LastUpdated)
{
    /// <summary>Gets an identifier value written into the body, or <see langword="null"/> for none.</summary>
    public string? Identifier { get; init; }

    /// <summary>Gets free text written into the body, to make the resource as large as a test needs; <see langword="null"/> for none.</summary>
    public string? Padding { get; init; }

    /// <summary>Gets a raw JSON object appended as a later <c>name</c> entry, such as one with an undecodable string; <see langword="null"/> for none.</summary>
    public string? RawLaterName { get; init; }

    public bool Matches(string key, List<string> alternatives) => key switch
    {
        "_id" => alternatives.Contains(Id),
        "given" => alternatives.Any(a => Given.StartsWith(a, StringComparison.OrdinalIgnoreCase)),
        "family" => alternatives.Any(a => Family.StartsWith(a, StringComparison.OrdinalIgnoreCase)),
        _ => alternatives.Any(a => Family.StartsWith(a, StringComparison.OrdinalIgnoreCase) || Given.StartsWith(a, StringComparison.OrdinalIgnoreCase)),
    };

    public string Json(bool reformatted = false)
    {
        if (reformatted)
        {
            // The same resource as another serializer might write it: members reordered, whitespace, escaped characters.
            return "{ \"name\" : [ { \"given\" : [ " + Escaped(Given) + " ] , \"family\" : " + Escaped(Family) + " } ] ,\n"
                + (Identifier is null ? string.Empty : $" \"identifier\" : [ {{ \"value\" : {Escaped(Identifier)} }} ] ,")
                + $" \"meta\" : {{ \"lastUpdated\" : \"{LastUpdated}\" , \"versionId\" : \"1\" }} , \"id\" : \"{Id}\" , \"resourceType\" : \"Patient\" }}";
        }

        return $"{{\"resourceType\":\"Patient\",\"id\":\"{Id}\",\"meta\":{{\"versionId\":\"1\",\"lastUpdated\":\"{LastUpdated}\"}},"
            + (Identifier is null ? string.Empty : $"\"identifier\":[{{\"value\":{JsonSerializer.Serialize(Identifier)}}}],")
            + (Padding is null ? string.Empty : $"\"text\":{{\"status\":\"generated\",\"div\":\"{Padding}\"}},")
            + $"\"name\":[{{\"family\":{JsonSerializer.Serialize(Family)},\"given\":[{JsonSerializer.Serialize(Given)}]}}{(RawLaterName is null ? string.Empty : "," + RawLaterName)}]}}";
    }

    /// <summary>A JSON string literal whose letters are written as <c>\u</c> escapes and whose slashes as <c>\/</c>.</summary>
    internal static string Escaped(string value) =>
        "\"" + string.Concat(value.Select(c => char.IsAsciiLetter(c) ? $"\\u{(int)c:x4}" : c == '/' ? "\\/" : JsonSerializer.Serialize(c.ToString())[1..^1])) + "\"";
}

/// <summary>One stored Observation, with the subject reference exactly as stored.</summary>
internal sealed record StoredObservation(string Id, string? Subject, string[] Codes, string LastUpdated)
{
    /// <summary>Gets the stored version id.</summary>
    public string Version { get; init; } = "1";

    /// <summary>Gets a raw JSON value written as the subject's <c>reference</c> in place of <see cref="Subject"/>, such as an undecodable string.</summary>
    public string? RawSubject { get; init; }

    /// <summary>Gets a raw JSON object appended as a later coding, such as one with an undecodable code; <see langword="null"/> for none.</summary>
    public string? RawLaterCoding { get; init; }

    /// <summary>Gets the raw JSON number of the stored quantity, whose precision is significant.</summary>
    public string Quantity { get; init; } = "1.50";

    /// <summary>Gets free text written into a note, to make the resource as large as a test needs; <see langword="null"/> for none.</summary>
    public string? Padding { get; init; }

    public string Json(bool reformatted = false)
    {
        string? reference = RawSubject ?? (Subject is null ? null : JsonSerializer.Serialize(Subject));
        if (reformatted)
        {
            string escapedCoding = string.Join(" , ", Codes.Select(code => $"{{ \"code\" : {StoredPatient.Escaped(code)} , \"system\" : {StoredPatient.Escaped("urn:example:witness")} }}"));
            string? escapedReference = RawSubject ?? (Subject is null ? null : StoredPatient.Escaped(Subject));
            return "{ "
                + (escapedReference is null ? string.Empty : $"\"subject\" : {{ \"reference\" : {escapedReference} }} ,\n ")
                + $"\"valueQuantity\" : {{ \"value\" : {Quantity} }} , \"code\" : {{ \"coding\" : [ {escapedCoding} ] }} , \"status\" : \"final\" ,"
                + $" \"meta\" : {{ \"lastUpdated\" : \"{LastUpdated}\" , \"versionId\" : \"{Version}\" }} , \"id\" : \"{Id}\" , \"resourceType\" : \"Observation\" }}";
        }

        string coding = string.Join(',', Codes.Select(code => $"{{\"system\":\"urn:example:witness\",\"code\":{JsonSerializer.Serialize(code)}}}").Concat(RawLaterCoding is null ? [] : [RawLaterCoding]));
        return $"{{\"resourceType\":\"Observation\",\"id\":\"{Id}\",\"meta\":{{\"versionId\":\"{Version}\",\"lastUpdated\":\"{LastUpdated}\"}},"
            + $"\"status\":\"final\",\"code\":{{\"coding\":[{coding}]}},\"valueQuantity\":{{\"value\":{Quantity}}}"
            + (Padding is null ? string.Empty : $",\"note\":[{{\"text\":\"{Padding}\"}}]")
            + (reference is null ? string.Empty : $",\"subject\":{{\"reference\":{reference}}}")
            + "}";
    }
}
