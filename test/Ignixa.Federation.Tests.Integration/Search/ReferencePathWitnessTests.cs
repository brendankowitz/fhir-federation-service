using System.Text.Json.Nodes;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The rule the reference-path run applies to the raw gateway pages, checked offline against synthetic Bundles built from
/// the committed seeds, so it cannot pass on a missing, extra, repeated or non-owner-qualified entry, a wrong search mode, or
/// an entry whose body is omitted or names another resource than its URL (another resourceType, id or Patient owner).
/// </summary>
public sealed class ReferencePathWitnessTests
{
    private const string East = "https://localhost:5001/tenant/1";
    private const string West = "https://localhost:5002";

    private static readonly Dictionary<string, SeededResource> Seeds = ReferenceSeedCorpus.All(East, West).ToDictionary(r => r.FullUrl, StringComparer.Ordinal);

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
    public void TheTokenExpectations_PassOnExactEntries_AndFailOnAMissingExtraOrWrongModeEntry()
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

    }

    // The distributed _has on the certification's own reverse-chain shape: a cross-owner id list. east's tok-e-1 names east's own
    // Patient/tok-pat-east, and west's obs-dup-xref names east's Patient/dup by absolute reference, so the gateway resolves both
    // subjects at east and sends west nothing.
    private static readonly string[] HasIds = ["tok-e-1", "obs-dup-xref"];
    private const string EastDup = East + "/Patient/dup";
    private const string WestDup = West + "/Patient/dup";

    [Fact]
    public void TheHasExpectation_IsEastsTwoPatients_ResolvedAtTheOwnersTheObservationsName()
    {
        ReferencePathWitness.AssertHas([Page(Entry("Patient", EastTokPatient, "match"), Entry("Patient", EastDup, "match"))], "_id", HasIds, East, West);
        ReferencePathWitness.AssertHas(
            [Page(Entry("Patient", EastTokPatient, "match")), Page(Entry("Patient", EastDup, "match"))], "_id", HasIds, East + "/", West);
    }

    [Fact]
    public void AHasAnswerWithWestsOwnDupInPlaceOfEasts_Fails()
    {
        // The absolute subject of obs-dup-xref names east's Patient/dup, so west's own Patient/dup is not part of the answer.
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas(
            [Page(Entry("Patient", EastTokPatient, "match"), Entry("Patient", WestDup, "match"))], "_id", HasIds, East, West), "west's Patient/dup replaces east's");
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas(
            [Page(Entry("Patient", EastTokPatient, "match"), Entry("Patient", EastDup, "match"), Entry("Patient", WestDup, "match"))], "_id", HasIds, East, West), "west's Patient/dup as well");
    }

    [Fact]
    public void AHasAnswer_FailsOnAMissingRepeatedOrWrongModeEntry()
    {
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas([Page(Entry("Patient", EastTokPatient, "match"))], "_id", HasIds, East, West), "missing east Patient/dup");
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas([Page(Entry("Patient", EastDup, "match"))], "_id", HasIds, East, West), "missing tok-pat-east");
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas(
            [Page(Entry("Patient", EastTokPatient, "match"), Entry("Patient", EastDup, "match"), Entry("Patient", EastDup, "match"))], "_id", HasIds, East, West), "repeated");
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas(
            [Page(Entry("Patient", EastTokPatient, "match"), Entry("Patient", EastDup, "include"))], "_id", HasIds, East, West), "marked include");
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas(
            [Page(Entry("Patient", EastTokPatient, "match"), Entry("Patient", EastDup, "match"), Entry("Patient", WestTokPatient, "match"))], "_id", HasIds, East, West), "an unnamed Patient");
    }

    [Fact]
    public void AHasOnACode_ResolvesEachSubjectAtTheOwnerStoringTheObservation()
    {
        ReferencePathWitness.AssertHas([Page(Entry("Patient", EastTokPatient, "match"), Entry("Patient", WestTokPatient, "match"))], "code", ["tok-amber"], East, West);
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertHas([Page(Entry("Patient", EastTokPatient, "match"))], "code", ["tok-amber"], East, West));
    }

    [Fact]
    public void ATokenList_NeedsThreeDistinctArms_EachWitnessedByAnExclusivePositive()
    {
        // The response for each list is exactly what the seeds imply, so only the arm check can fail it: a typo, a repeated arm
        // or a missing arm shrinks the real answer and the seed-derived expectation together.
        foreach ((string type, string parameter, string[] arms) in new[]
        {
            ("Patient", "_id", new[] { "dup", "ref-a", "ref-b" }),
            ("Observation", "_id", new[] { "obs-dup", "ref-a-rel", "ref-b-rel" }),
            ("Observation", "code", new[] { "tok-amber", "tok-basalt", "tok-coral" }),
        })
        {
            IReadOnlyList<SeededResource> committed = ReferenceSeedCorpus.All(East, West);
            string[] Matches(string[] listed) => TokenMatches(committed, type, parameter, listed);
            ReferencePathWitness.AssertTokenList([Page(Matches(arms))], type, parameter, arms, East, West);

            string[] typo = [arms[0], arms[1], arms[2] + "x"];
            Should.Throw<ShouldAssertException>(
                () => ReferencePathWitness.AssertTokenList([Page(Matches(typo))], type, parameter, typo, East, West), $"{type}.{parameter}: a typo arm");
            string[] twoArms = [arms[0], arms[1]];
            Should.Throw<ShouldAssertException>(
                () => ReferencePathWitness.AssertTokenList([Page(Matches(twoArms))], type, parameter, twoArms, East, West), $"{type}.{parameter}: two arms");
            string[] repeated = [arms[0], arms[1], arms[0]];
            Should.Throw<ShouldAssertException>(
                () => ReferencePathWitness.AssertTokenList([Page(Matches(repeated))], type, parameter, repeated, East, West), $"{type}.{parameter}: a repeated arm");
            // Four alternatives as written, three distinct: spec section 7.5 counts the written alternatives.
            string[] fourWritten = [arms[0], arms[1], arms[2], arms[0]];
            Should.Throw<ShouldAssertException>(
                () => ReferencePathWitness.AssertTokenList([Page(Matches(fourWritten))], type, parameter, fourWritten, East, West), $"{type}.{parameter}: a duplicate alternative");
        }
    }

    [Fact]
    public void AnIdArm_NeedsAnExclusivePositiveOnEveryConfiguredOwner_NotOnJustOne()
    {
        // One owner's row for an arm is dropped from the seeds the witness sees, and its entry from the response, so the answer is
        // exactly what the remaining seeds imply. Only the per-owner arm rule can fail it: the arm is still held on the other owner.
        IReadOnlyList<SeededResource> committed = ReferenceSeedCorpus.All(East, West);
        var accepted = new List<string>();
        foreach ((string type, string id, string[] arms) in new[]
        {
            ("Observation", "ref-a-rel", new[] { "obs-dup", "ref-a-rel", "ref-b-rel" }),
            ("Patient", "ref-a", new[] { "dup", "ref-a", "ref-b" }),
        })
        {
            foreach (string owner in new[] { East, West })
            {
                SeededResource[] without = [.. committed.Where(r => r.Owner != owner || r.Type != type || r.Id != id)];
                without.Length.ShouldBe(committed.Count - 1);
                try
                {
                    ReferencePathWitness.AssertTokenList([Page(TokenMatches(without, type, "_id", arms))], type, "_id", arms, without, [East, West]);
                    accepted.Add($"{type}/{id} dropped from {owner} only");
                }
                catch (ShouldAssertException)
                {
                    // Rejected, as required.
                }
            }
        }

        accepted.ShouldBeEmpty("Each of these is an _id arm with no positive on one owner, and was accepted.");
    }

    // Every request the run judges, as the entries the seeds imply for it, with the assertion that judges it.
    private static IEnumerable<(string Name, string[] Pages, Action<string[]> Assert)> JudgedAnswers()
    {
        IReadOnlyList<SeededResource> committed = ReferenceSeedCorpus.All(East, West);
        yield return ("_revinclude", [Page([.. Dups, .. Observations.Select(u => Observation(u, "include"))])], pages => ReferencePathWitness.AssertRevInclude(pages, East, West));
        yield return ("forward chain", [Page([.. Observations.Select(u => Observation(u, "match"))])], pages => ReferencePathWitness.AssertForwardChain(pages, East, West));
        foreach ((string type, string parameter, string[] arms) in new[]
        {
            ("Patient", "_id", new[] { "dup", "ref-a", "ref-b" }),
            ("Observation", "_id", new[] { "obs-dup", "ref-a-rel", "ref-b-rel" }),
            ("Observation", "code", new[] { "tok-amber", "tok-basalt", "tok-coral" }),
        })
        {
            yield return ($"{type}?{parameter} list", [Page(TokenMatches(committed, type, parameter, arms))], pages => ReferencePathWitness.AssertTokenList(pages, type, parameter, arms, East, West));
        }

        string[] matches = [Entry("Observation", EastObservation, "match"), Entry("Observation", CrossOwnerObservation, "match"), Entry("Observation", WestObservation, "match")];
        string[] includes = [Entry("Patient", EastTokPatient, "include"), Entry("Patient", $"{East}/Patient/dup", "include"), Entry("Patient", WestTokPatient, "include")];
        yield return ("_include unpaged", [Page([.. matches, .. includes])], pages => ReferencePathWitness.AssertInclude(pages, PagedIds, 3, East, West));
        yield return (
            "_include paged",
            [Page(matches[0], includes[0]), Page(matches[1], includes[1]), Page(matches[2], includes[2])],
            pages => ReferencePathWitness.AssertInclude(pages, PagedIds, 1, East, West));
        yield return (
            "_has on an _id list",
            [Page(Entry("Patient", EastTokPatient, "match"), Entry("Patient", EastDup, "match"))],
            pages => ReferencePathWitness.AssertHas(pages, "_id", HasIds, East, West));
        yield return (
            "_has on a code",
            [Page(Entry("Patient", EastTokPatient, "match"), Entry("Patient", WestTokPatient, "match"))],
            pages => ReferencePathWitness.AssertHas(pages, "code", ["tok-amber"], East, West));
    }

    [Fact]
    public void AnEntryWhoseBodyIsOmittedOrNamesAnotherResource_Fails_OnEveryPathTheWitnessJudges()
    {
        // The URLs and modes stay as the seeds imply; only a body changes. Every match and every include is a defect site, on the
        // token lists, _include, _has, _revinclude and the forward chain alike.
        var accepted = new List<string>();
        foreach ((string name, string[] pages, Action<string[]> judge) in JudgedAnswers())
        {
            judge(pages);
            foreach ((string defect, string[] defective) in BodyDefects(pages))
            {
                try
                {
                    judge(defective);
                    accepted.Add($"{name}: {defect}");
                }
                catch (ShouldAssertException)
                {
                    // Rejected, as required.
                }
            }
        }

        accepted.ShouldBeEmpty("Each of these answers keeps its URLs and modes, has a defective body, and was accepted.");
    }

    [Fact]
    public void TheTwoDups_WithTheirOwnerMarkersSwapped_Fail()
    {
        // Same resourceType, same id, same URLs and modes: only the given name (east Eli, west Gus) tells the owners apart.
        string eastDup = Entry("Patient", EastDup, "match");
        string westDup = Entry("Patient", WestDup, "match");
        eastDup.ShouldContain("Eli");
        westDup.ShouldContain("Gus");
        string eastWithGus = eastDup.Replace("Eli", "Gus", StringComparison.Ordinal);
        string westWithEli = westDup.Replace("Gus", "Eli", StringComparison.Ordinal);
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertRevInclude(
            [Page([eastWithGus, westWithEli, .. Observations.Select(u => Observation(u, "include"))])], East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertRevInclude(
            [Page([eastDup, westDup.Replace("Gus", "Eli", StringComparison.Ordinal), .. Observations.Select(u => Observation(u, "include"))])], East, West));
    }

    [Fact]
    public void ACodeArm_NeedsAnExclusivePositiveOnEveryConfiguredOwner_EvenOneWithNoRowsForCode()
    {
        string[] arms = ["tok-amber", "tok-basalt", "tok-coral"];
        string[] owners = [East, West];
        IReadOnlyList<SeededResource> seeds = ReferenceSeedCorpus.All(East, West);
        string[] matches(IReadOnlyList<SeededResource> held) => [.. held.Where(r => r.Type == "Observation" && r.Codes.Any(arms.Contains)).Select(r => Entry("Observation", r.FullUrl, "match"))];
        ReferencePathWitness.AssertTokenList([Page(matches(seeds))], "Observation", "code", arms, seeds, owners);

        // West holds Patients but no Observation, so no coded row names it: its arm has no witness there.
        SeededResource[] eastOnly = [.. seeds.Where(r => r.Owner != West || r.Type != "Observation")];
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertTokenList([Page(matches(eastOnly))], "Observation", "code", arms, eastOnly, owners));
        // West holds no row at all: deriving the owners from the rows would check east alone and pass.
        SeededResource[] noWestRows = [.. seeds.Where(r => r.Owner != West)];
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertTokenList([Page(matches(noWestRows))], "Observation", "code", arms, noWestRows, owners));
    }

    [Fact]
    public void AnOwner_NeedsAnExcludedControl_ARowOfTheTypeHoldingNoArm()
    {
        // Each owner's non-arm rows are dropped in turn. The response is exactly what the seeds imply, so every other check holds:
        // only the missing control can fail it, because a list that matched every stored row would then go unnoticed.
        foreach ((string type, string parameter, string[] arms) in new[]
        {
            ("Patient", "_id", new[] { "dup", "ref-a", "ref-b" }),
            ("Observation", "_id", new[] { "obs-dup", "ref-a-rel", "ref-b-rel" }),
            ("Observation", "code", new[] { "tok-amber", "tok-basalt", "tok-coral" }),
        })
        {
            IReadOnlyList<SeededResource> seeds = ReferenceSeedCorpus.All(East, West);
            bool holdsAnArm(SeededResource r) => parameter == "_id" ? arms.Contains(r.Id) : r.Codes.Any(arms.Contains);
            foreach (string owner in new[] { East, West })
            {
                SeededResource[] withoutControl = [.. seeds.Where(r => r.Owner != owner || r.Type != type || holdsAnArm(r))];
                string[] matches = [.. withoutControl.Where(r => r.Type == type && holdsAnArm(r)).Select(r => Entry(type, r.FullUrl, "match"))];
                Should.Throw<ShouldAssertException>(
                    () => ReferencePathWitness.AssertTokenList([Page(matches)], type, parameter, arms, withoutControl, [East, West]), $"{type}.{parameter} on {owner} without an excluded control");
            }
        }
    }

    [Fact]
    public void TheIncludeExpectation_RequiresEachSubjectOnceAtItsOwnersBase()
    {
        string[] ids = ["tok-e-1", "tok-w-1"];
        string[] matches = [$"{East}/Observation/tok-e-1", $"{West}/Observation/tok-w-1"];
        string[] includes = [$"{East}/Patient/tok-pat-east", $"{West}/Patient/tok-pat-west"];
        string[] all = [.. matches.Select(u => Entry("Observation", u, "match")), .. includes.Select(u => Entry("Patient", u, "include"))];
        ReferencePathWitness.AssertInclude([Page(all)], ids, 2, East, West);

        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude([Page([.. all.Take(3)])], ids, 2, East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude([Page([.. all, all[2]])], ids, 2, East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [Page([.. matches.Select(u => Entry("Observation", u, "match")), .. includes.Select(u => Entry("Patient", u, "match"))])], ids, 2, East, West));
    }

    // One Observation per page, as _count=1 pages them; the includes of each page come from that page's match alone.
    private const string EastObservation = East + "/Observation/tok-e-1";
    private const string WestObservation = West + "/Observation/tok-w-1";
    private const string CrossOwnerObservation = West + "/Observation/obs-dup-xref";
    private const string EastTokPatient = East + "/Patient/tok-pat-east";
    private const string WestTokPatient = West + "/Patient/tok-pat-west";
    private static readonly string[] PagedIds = ["tok-e-1", "tok-w-1", "obs-dup-xref"];

    [Fact]
    public void AnUnpagedInclude_NamesEachSubjectOnce_AndTheCrossOwnerSubjectAtItsOwnersBase()
    {
        string[] matches = [Entry("Observation", EastObservation, "match"), Entry("Observation", CrossOwnerObservation, "match"), Entry("Observation", WestObservation, "match")];
        string[] includes = [Entry("Patient", EastTokPatient, "include"), Entry("Patient", $"{East}/Patient/dup", "include"), Entry("Patient", WestTokPatient, "include")];
        ReferencePathWitness.AssertInclude([Page([.. matches, .. includes])], PagedIds, 3, East, West);

        // West's own Patient/dup in place of the east one the absolute subject names.
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [Page([.. matches, includes[0], Entry("Patient", $"{West}/Patient/dup", "include"), includes[2]])], PagedIds, 3, East, West));
        // The matches spread over pages that hold fewer than the page size implies.
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [Page(matches[0], includes[0]), Page(matches[1], matches[2], includes[1], includes[2])], PagedIds, 3, East, West));
    }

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
            1,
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
            1,
            East,
            West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [
                Page(Entry("Observation", EastObservation, "match")),
                Page(Entry("Observation", CrossOwnerObservation, "match")),
                Page(Entry("Observation", WestObservation, "match"), Entry("Patient", EastTokPatient, "include"), Entry("Patient", WestTokPatient, "include"), Entry("Patient", $"{East}/Patient/dup", "include")),
            ],
            PagedIds,
            1,
            East,
            West),
            "every include on the last page");
    }

    [Fact]
    public void AnOversizedPage_Fails_EvenWhenEveryMatchAndIncludeIsPresentOnce()
    {
        // _count=1 pages one match at a time. One page holding all three matches and their includes, then an empty page, has every
        // entry once and more than one page, but never exercises the split.
        string[] everything =
        [
            Entry("Observation", EastObservation, "match"),
            Entry("Observation", CrossOwnerObservation, "match"),
            Entry("Observation", WestObservation, "match"),
            Entry("Patient", EastTokPatient, "include"),
            Entry("Patient", $"{East}/Patient/dup", "include"),
            Entry("Patient", WestTokPatient, "include"),
        ];
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude([Page(everything), Page()], PagedIds, 1, East, West), "one oversized page, then an empty page");
        Should.Throw<ShouldAssertException>(
            () => ReferencePathWitness.AssertInclude(
                [Page(everything[0], everything[1], everything[3], everything[4]), Page(everything[2], everything[5])], PagedIds, 1, East, West),
            "two matches on the first page");
        ReferencePathWitness.AssertInclude([Page(everything[..2].Concat(everything[3..5]).ToArray()), Page(everything[2], everything[5])], PagedIds, 2, East, West);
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
        ReferencePathWitness.AssertInclude(pages, ids, 1, East, West);

        // A page that matches both names the Patient once; the repeat within one page, or an include on a page that
        // matched no Observation naming it, is still wrong.
        ReferencePathWitness.AssertInclude(
            [Page(Entry("Observation", EastObservation, "match"), Entry("Observation", $"{East}/Observation/tok-e-2", "match"), Entry("Patient", EastTokPatient, "include"))], ids, 2, East, West);
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [Page(Entry("Observation", EastObservation, "match"), Entry("Observation", $"{East}/Observation/tok-e-2", "match"), Entry("Patient", EastTokPatient, "include"), Entry("Patient", EastTokPatient, "include"))], ids, 2, East, West));
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [pages[0], Page(Entry("Observation", $"{East}/Observation/tok-e-2", "match"))], ids, 1, East, West));
    }

    [Fact]
    public void ACrossOwnerSubject_IsIncludedFromTheOwnerItNames_NotFromTheOwnerStoringTheObservation()
    {
        // obs-dup-xref is stored on west and names east's Patient/dup: west's own Patient/dup is not what it includes.
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertInclude(
            [Page(Entry("Observation", CrossOwnerObservation, "match"), Entry("Patient", $"{West}/Patient/dup", "include"))], ["obs-dup-xref"], 1, East, West));
        ReferencePathWitness.AssertInclude(
            [Page(Entry("Observation", CrossOwnerObservation, "match"), Entry("Patient", $"{East}/Patient/dup", "include"))], ["obs-dup-xref"], 1, East, West);
    }

    private static void RevIncludeFails(IEnumerable<string> includes) =>
        Should.Throw<ShouldAssertException>(() => ReferencePathWitness.AssertRevInclude(
            [Page([.. Dups, .. includes.Select(u => Observation(u, "include"))])], East, West));

    private static string Entry(string type, string fullUrl, string mode)
    {
        // The body carries the identity the witness checks, and nothing else: the id from the URL and, for a seeded Patient, its
        // seeded given name (the owner marker).
        string name = Seeds.TryGetValue(fullUrl, out SeededResource? seed) && seed.Given is { } given ? $",\"name\":[{{\"given\":[\"{given}\"]}}]" : string.Empty;
        return $$$"""{"fullUrl":"{{{fullUrl}}}","search":{"mode":"{{{mode}}}"},"resource":{"resourceType":"{{{type}}}","id":"{{{fullUrl[(fullUrl.LastIndexOf('/', StringComparison.Ordinal) + 1)..]}}}"{{{name}}}}}""";
    }

    private static string Page(params string[] entries) =>
        $$"""{"resourceType":"Bundle","type":"searchset","entry":[{{string.Join(",", entries)}}]}""";

    private static string Patient(string fullUrl) => Entry("Patient", fullUrl, "match");

    private static string Observation(string fullUrl, string mode) => Entry("Observation", fullUrl, mode);

    private static string[] TokenMatches(IReadOnlyList<SeededResource> seeds, string type, string parameter, string[] arms) =>
        [.. seeds.Where(r => r.Type == type && (parameter == "_id" ? arms.Contains(r.Id) : r.Codes.Any(arms.Contains))).Select(r => Entry(type, r.FullUrl, "match"))];

    // The same pages with one entry's body (the resource) changed, entries keeping their URL and mode: omitted, a different
    // resourceType, a different id, or swapped with another entry's body of another identity. Bodies of the same identity
    // (east's and west's Observation/ref-dup-own) are skipped: the witness compares identity only, so it cannot tell them apart.
    private static IEnumerable<(string Defect, string[] Pages)> BodyDefects(string[] pages)
    {
        static string[] Edit(string[] pages, Action<Func<(int Page, int Entry), JsonObject>> change)
        {
            JsonNode[] documents = [.. pages.Select(p => JsonNode.Parse(p)!)];
            change(at => documents[at.Page]["entry"]![at.Entry]!.AsObject());
            return [.. documents.Select(d => d.ToJsonString())];
        }

        (int Page, int Entry)[] positions =
        [
            .. pages.SelectMany((page, p) => Enumerable.Range(0, JsonNode.Parse(page)!["entry"]!.AsArray().Count).Select(e => (p, e))),
        ];
        JsonObject Original((int Page, int Entry) at) => JsonNode.Parse(pages[at.Page])!["entry"]![at.Entry]!.AsObject();

        foreach ((int Page, int Entry) at in positions)
        {
            string url = Original(at)["fullUrl"]!.GetValue<string>();
            string type = Original(at)["resource"]!["resourceType"]!.GetValue<string>();
            string id = Original(at)["resource"]!["id"]!.GetValue<string>();
            yield return ($"resource omitted from {url}", Edit(pages, entry => entry(at).Remove("resource")));
            yield return ($"{url} with resourceType {type} changed", Edit(pages, entry => entry(at)["resource"]!["resourceType"] = type == "Patient" ? "Observation" : "Patient"));
            yield return ($"{url} with id {id} changed", Edit(pages, entry => entry(at)["resource"]!["id"] = id + "-other"));
        }

        for (int i = 0; i < positions.Length; i++)
        {
            for (int j = i + 1; j < positions.Length; j++)
            {
                (int Page, int Entry) a = positions[i], b = positions[j];
                if (Original(a)["resource"]!.ToJsonString() == Original(b)["resource"]!.ToJsonString())
                {
                    continue;
                }

                yield return (
                    $"bodies of {Original(a)["fullUrl"]} and {Original(b)["fullUrl"]} swapped",
                    Edit(pages, entry =>
                    {
                        JsonNode first = entry(a)["resource"]!.DeepClone();
                        JsonNode second = entry(b)["resource"]!.DeepClone();
                        entry(a)["resource"] = second;
                        entry(b)["resource"] = first;
                    }));
            }
        }
    }
}
