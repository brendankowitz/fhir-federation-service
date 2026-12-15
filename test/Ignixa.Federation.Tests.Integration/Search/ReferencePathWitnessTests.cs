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
        string[] amber = [$"{East}/Observation/tok-e-1", $"{West}/Observation/tok-w-1"];
        ReferencePathWitness.AssertTokenList([Page([.. amber.Select(u => Entry("Observation", u, "match"))])], "Observation", "code", ["tok-amber"], East, West);

        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertTokenList(
            [Page([Entry("Observation", amber[0], "match")])], "Observation", "code", ["tok-amber"], East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertTokenList(
            [Page([.. amber.Select(u => Entry("Observation", u, "match")), Entry("Observation", $"{East}/Observation/tok-e-2", "match")])], "Observation", "code", ["tok-amber"], East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertTokenList(
            [Page([Entry("Observation", amber[0], "include"), Entry("Observation", amber[1], "match")])], "Observation", "code", ["tok-amber"], East, West));

        string[] patients = [$"{East}/Patient/tok-pat-east", $"{West}/Patient/tok-pat-west"];
        ReferencePathWitness.AssertHas([Page([.. patients.Select(u => Entry("Patient", u, "match"))])], "tok-amber", East, West);
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas([Page([Entry("Patient", patients[0], "match")])], "tok-amber", East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas(
            [Page([.. patients.Select(u => Entry("Patient", u, "match")), Entry("Patient", $"{East}/Patient/dup", "match")])], "tok-amber", East, West));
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
