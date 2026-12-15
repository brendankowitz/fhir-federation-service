using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The rule the reference-path run applies to the raw gateway pages, checked offline against synthetic Bundles built from
/// the committed seeds, so it cannot pass on a missing, extra, repeated or non-owner-qualified entry, or a wrong search mode.
/// </summary>
public sealed class ReferencePathWitnessTests
{
    private const string East = "https://localhost:5001/tenant/1";
    private const string West = "https://localhost:5002";

    private static IReadOnlyList<string> Observations => ReferenceSeedCorpus.ObservationsOfTheSharedPatients(East, West);

    private static string[] Dups => [Patient($"{East}/Patient/dup"), Patient($"{West}/Patient/dup")];

    [Fact]
    public void TheExpectedEntries_Pass_OnOnePageOrSplitAcrossPages()
    {
        Observations.Count.ShouldBe(6, "three Observations on each owner name a shared Orchid");
        ReferencePathWitness.AssertRevInclude([Page([.. Dups, .. Observations.Select(u => Observation(u, "include"))])], East, West);
        ReferencePathWitness.AssertRevInclude(
            [Page([Dups[0], .. Observations.Take(2).Select(u => Observation(u, "include"))]), Page([Dups[1], .. Observations.Skip(2).Select(u => Observation(u, "include"))])],
            East + "/",
            West);
        ReferencePathWitness.AssertForwardChain([Page([.. Observations.Select(u => Observation(u, "match"))])], East, West);
    }

    [Fact]
    public void AnIncludeAtTheOtherOwnersBase_Fails() =>
        RevIncludeFails(Observations.Select(u => u.StartsWith(East, StringComparison.Ordinal) ? u.Replace(East, West, StringComparison.Ordinal) : u));

    [Fact]
    public void AMissingInclude_Fails() => RevIncludeFails(Observations.Skip(1));

    [Fact]
    public void ARepeatedInclude_Fails() => RevIncludeFails([.. Observations, Observations[0]]);

    [Fact]
    public void AnIncludeNamingAnotherPatient_Fails() => RevIncludeFails([.. Observations, $"{East}/Observation/ref-a-rel"]);

    [Fact]
    public void ARelativeOrVersionedInclude_Fails()
    {
        RevIncludeFails([.. Observations.Skip(1), "Observation/obs-dup"]);
        RevIncludeFails([.. Observations.Skip(1), Observations[0] + "/_history/1"]);
    }

    [Fact]
    public void AnIncludeMarkedMatch_Fails() =>
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertRevInclude(
            [Page([.. Dups, Observation(Observations[0], "match"), .. Observations.Skip(1).Select(u => Observation(u, "include"))])], East, West));

    [Fact]
    public void AMissingOrchidMatch_Fails() =>
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertRevInclude(
            [Page([Dups[0], .. Observations.Select(u => Observation(u, "include"))])], East, West));

    [Fact]
    public void AForwardChainEntryMarkedInclude_Fails() =>
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertForwardChain(
            [Page([Observation(Observations[0], "include"), .. Observations.Skip(1).Select(u => Observation(u, "match"))])], East, West));

    [Fact]
    public void AForwardChainMissingAnOwnersObservations_Fails() =>
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertForwardChain(
            [Page([.. Observations.Where(u => u.StartsWith(East, StringComparison.Ordinal)).Select(u => Observation(u, "match"))])], East, West));

    [Fact]
    public void TheTokenAndHasExpectations_PassOnExactEntries_AndFailOnAMissingExtraOrWrongModeEntry()
    {
        string[] codes = ["tok-amber", "tok-basalt", "tok-coral"];
        string[] amber = [$"{East}/Observation/tok-e-1", $"{West}/Observation/tok-w-1"];
        string[] positives = [.. amber, $"{East}/Observation/tok-e-2", $"{West}/Observation/tok-w-2", $"{East}/Observation/tok-e-3", $"{West}/Observation/tok-w-3"];
        string[] all = [.. positives.Select(u => Entry("Observation", u, "match"))];
        ReferencePathWitness.AssertTokenList([Page(all)], "Observation", "code", codes, East, West);

        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertTokenList([Page([.. all.Skip(1)])], "Observation", "code", codes, East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertTokenList(
            [Page([.. all, Entry("Observation", $"{East}/Observation/tok-e-4", "match")])], "Observation", "code", codes, East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertTokenList(
            [Page([Entry("Observation", positives[0], "include"), .. all.Skip(1)])], "Observation", "code", codes, East, West));

        string[] patients = [$"{East}/Patient/tok-pat-east", $"{West}/Patient/tok-pat-west"];
        ReferencePathWitness.AssertHas([Page([.. patients.Select(u => Entry("Patient", u, "match"))])], "tok-amber", East, West);
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas([Page([Entry("Patient", patients[0], "match")])], "tok-amber", East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas(
            [Page([.. patients.Select(u => Entry("Patient", u, "match")), Entry("Patient", $"{East}/Patient/dup", "match")])], "tok-amber", East, West));
    }

    [Fact]
    public void ATokenList_NeedsThreeDistinctArms_EachWitnessedByAnExclusivePositive()
    {
        // The response for each list is exactly what the seeds imply, so only the arm check can fail it: a typo, a repeated arm
        // or a missing arm shrinks the real answer and the seed-derived expectation together.
        static string[] Matches(string type, string parameter, string[] arms) =>
            [.. ReferenceSeedCorpus.All(East, West)
                .Where(r => r.Type == type && (parameter == "_id" ? arms.Contains(r.Id) : r.Codes.Any(arms.Contains)))
                .Select(r => Entry(type, r.FullUrl, "match"))];

        foreach ((string type, string parameter, string[] arms) in new[]
        {
            ("Patient", "_id", new[] { "dup", "ref-a", "ref-b" }),
            ("Observation", "_id", new[] { "obs-dup", "ref-a-rel", "ref-b-rel" }),
            ("Observation", "code", new[] { "tok-amber", "tok-basalt", "tok-coral" }),
        })
        {
            ReferencePathWitness.AssertTokenList([Page(Matches(type, parameter, arms))], type, parameter, arms, East, West);

            string[] typo = [arms[0], arms[1], arms[2] + "x"];
            Should.Throw<ShouldAssertException>(
                () => ReferencePathWitness.AssertTokenList([Page(Matches(type, parameter, typo))], type, parameter, typo, East, West), $"{type}.{parameter}: a typo arm");
            string[] twoArms = [arms[0], arms[1]];
            Should.Throw<ShouldAssertException>(
                () => ReferencePathWitness.AssertTokenList([Page(Matches(type, parameter, twoArms))], type, parameter, twoArms, East, West), $"{type}.{parameter}: two arms");
            string[] repeated = [arms[0], arms[1], arms[0]];
            Should.Throw<ShouldAssertException>(
                () => ReferencePathWitness.AssertTokenList([Page(Matches(type, parameter, repeated))], type, parameter, repeated, East, West), $"{type}.{parameter}: a repeated arm");
        }
    }

    [Fact]
    public void TheIncludeExpectation_RequiresEachSubjectOnceAtItsOwnersBase()
    {
        string[] ids = ["tok-e-1", "tok-w-1"];
        string[] matches = [$"{East}/Observation/tok-e-1", $"{West}/Observation/tok-w-1"];
        string[] includes = [$"{East}/Patient/tok-pat-east", $"{West}/Patient/tok-pat-west"];
        string[] all = [.. matches.Select(u => Entry("Observation", u, "match")), .. includes.Select(u => Entry("Patient", u, "include"))];
        ReferencePathWitness.AssertInclude([Page(all)], ids, East, West);

        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude([Page([.. all.Take(3)])], ids, East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude([Page([.. all, all[2]])], ids, East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [Page([.. matches.Select(u => Entry("Observation", u, "match")), .. includes.Select(u => Entry("Patient", u, "match"))])], ids, East, West));
    }

    // One Observation per page, as _count=1 pages them; the includes of each page come from that page's match alone.
    private const string EastObservation = East + "/Observation/tok-e-1";
    private const string WestObservation = West + "/Observation/tok-w-1";
    private const string CrossOwnerObservation = West + "/Observation/obs-dup-xref";
    private const string EastTokPatient = East + "/Patient/tok-pat-east";
    private const string WestTokPatient = West + "/Patient/tok-pat-west";
    private static readonly string[] PagedIds = ["tok-e-1", "tok-w-1", "obs-dup-xref"];

    [Fact]
    public void Includes_AreJudgedPerPage_FromThatPagesMatches()
    {
        // The cross-owner Observation lives on west and names east's Patient/dup by an absolute reference.
        ReferencePathWitness.AssertInclude(
            [
                Page(Entry("Observation", EastObservation, "match"), Entry("Patient", EastTokPatient, "include")),
                Page(Entry("Observation", CrossOwnerObservation, "match"), Entry("Patient", $"{East}/Patient/dup", "include")),
                Page(Entry("Observation", WestObservation, "match"), Entry("Patient", WestTokPatient, "include")),
            ],
            PagedIds,
            East,
            West);
    }

    [Fact]
    public void AnIncludeOnAnotherPagesMatchPage_Fails()
    {
        // Every Patient is present exactly once and every match is too, so a check over the whole search passes; the page rule does not.
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [
                Page(Entry("Observation", EastObservation, "match"), Entry("Patient", WestTokPatient, "include")),
                Page(Entry("Observation", CrossOwnerObservation, "match"), Entry("Patient", $"{East}/Patient/dup", "include")),
                Page(Entry("Observation", WestObservation, "match"), Entry("Patient", EastTokPatient, "include")),
            ],
            PagedIds,
            East,
            West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [
                Page(Entry("Observation", EastObservation, "match")),
                Page(Entry("Observation", CrossOwnerObservation, "match")),
                Page(Entry("Observation", WestObservation, "match"), Entry("Patient", EastTokPatient, "include"), Entry("Patient", WestTokPatient, "include"), Entry("Patient", $"{East}/Patient/dup", "include")),
            ],
            PagedIds,
            East,
            West),
            "every include on the last page");
    }

    [Fact]
    public void APatientIncludedOnTwoPages_IsLegitimateWhenBothPagesMatchAnObservationNamingIt()
    {
        string[] ids = ["tok-e-1", "tok-e-2"];
        string[] pages =
        [
            Page(Entry("Observation", EastObservation, "match"), Entry("Patient", EastTokPatient, "include")),
            Page(Entry("Observation", $"{East}/Observation/tok-e-2", "match"), Entry("Patient", EastTokPatient, "include")),
        ];
        ReferencePathWitness.AssertInclude(pages, ids, East, West);

        // A page that matches both names the Patient once; the repeat within one page, or an include on a page that
        // matched no Observation naming it, is still wrong.
        ReferencePathWitness.AssertInclude(
            [Page(Entry("Observation", EastObservation, "match"), Entry("Observation", $"{East}/Observation/tok-e-2", "match"), Entry("Patient", EastTokPatient, "include"))], ids, East, West);
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [Page(Entry("Observation", EastObservation, "match"), Entry("Observation", $"{East}/Observation/tok-e-2", "match"), Entry("Patient", EastTokPatient, "include"), Entry("Patient", EastTokPatient, "include"))], ids, East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [pages[0], Page(Entry("Observation", $"{East}/Observation/tok-e-2", "match"))], ids, East, West));
    }

    [Fact]
    public void ACrossOwnerSubject_IsIncludedFromTheOwnerItNames_NotFromTheOwnerStoringTheObservation()
    {
        // obs-dup-xref is stored on west and names east's Patient/dup: west's own Patient/dup is not what it includes.
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [Page(Entry("Observation", CrossOwnerObservation, "match"), Entry("Patient", $"{West}/Patient/dup", "include"))], ["obs-dup-xref"], East, West));
        ReferencePathWitness.AssertInclude(
            [Page(Entry("Observation", CrossOwnerObservation, "match"), Entry("Patient", $"{East}/Patient/dup", "include"))], ["obs-dup-xref"], East, West);
    }

    private static void RevIncludeFails(IEnumerable<string> includes) =>
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertRevInclude(
            [Page([.. Dups, .. includes.Select(u => Observation(u, "include"))])], East, West));

    private static string Entry(string type, string fullUrl, string mode) =>
        $$$"""{"fullUrl":"{{{fullUrl}}}","search":{"mode":"{{{mode}}}"},"resource":{"resourceType":"{{{type}}}","id":"{{{fullUrl[(fullUrl.LastIndexOf('/', StringComparison.Ordinal) + 1)..]}}}"}}""";

    private static string Page(params string[] entries) =>
        $$"""{"resourceType":"Bundle","type":"searchset","entry":[{{string.Join(",", entries)}}]}""";

    private static string Patient(string fullUrl) =>
        $$$"""{"fullUrl":"{{{fullUrl}}}","search":{"mode":"match"},"resource":{"resourceType":"Patient","id":"dup","name":[{"family":"Orchid"}]}}""";

    private static string Observation(string fullUrl, string mode) =>
        $$$"""{"fullUrl":"{{{fullUrl}}}","search":{"mode":"{{{mode}}}"},"resource":{"resourceType":"Observation","id":"{{{fullUrl[(fullUrl.LastIndexOf('/', StringComparison.Ordinal) + 1)..]}}}"}}""";
}
