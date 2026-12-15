using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// What counts as a correct run of the certified reference paths over the committed seeds, read from the raw gateway
/// Bundle pages (<see cref="NameWalkthroughWitness.Read"/>): the same rule for the scripted owners offline and for the opt-in
/// native run. The two reference paths, the token OR lists and the narrow <c>_include</c> and <c>_has</c> requests all compare
/// to entries derived from the committed seeds. Full URLs compare as strings, so a relative, versioned or other-owner URL
/// fails, as does a missing, extra or repeated entry, or an entry in the wrong search mode. Each entry's body must also carry
/// the identity of the seeded resource behind its URL (resourceType, id and, for a Patient, the owner's given name), so an
/// omitted body, or one naming another resource, fails even under the right URL and mode. Nothing else in the body is
/// checked: east's and west's Observation/ref-dup-own share type and id and differ only in their subject, so their bodies
/// swapped still pass.
/// </summary>
internal static class ReferencePathWitness
{
    /// <summary>
    /// <c>Patient?name=Orchid&amp;_revinclude=Observation:subject</c>: exactly the two shared Orchids as matches, and as includes
    /// exactly every committed Observation that names either of them, each at its own owner's base.
    /// </summary>
    public static void AssertRevInclude(IEnumerable<string> rawPageBodies, string eastBase, string westBase)
    {
        IReadOnlyList<SeededResource> seeds = ReferenceSeedCorpus.All(eastBase.TrimEnd('/'), westBase.TrimEnd('/'));
        IReadOnlyList<NameWalkthroughWitness.Entry> entries = NameWalkthroughWitness.Read(rawPageBodies);
        entries.Where(e => e.Mode == "match").Select(e => (e.FullUrl, e.ResourceType, e.Id)).OrderBy(e => e.FullUrl, StringComparer.Ordinal).ShouldBe(
            new[] { eastBase, westBase }.Select(b => (FullUrl: NameWalkthroughWitness.DupUrl(b), ResourceType: "Patient", Id: ReferenceSeedCorpus.SharedId)).OrderBy(e => e.FullUrl, StringComparer.Ordinal),
            "The matches must be exactly the two Orchids, at their owners' canonical URLs.");
        AssertBodies(entries.Where(e => e.Mode == "match"), seeds, "Patient?name=Orchid&_revinclude=Observation:subject");
        NameWalkthroughWitness.Entry[] includes = [.. entries.Where(e => e.Mode == "include")];
        ShouldBeTheObservationsOfTheSharedPatients(includes, seeds, eastBase, westBase, "include");
        entries.ShouldAllBe(e => e.Mode == "match" || e.Mode == "include", "No other entry may appear.");
    }

    /// <summary>
    /// <c>Observation?subject:Patient.name=Orchid</c>: as matches, exactly every committed Observation that names either shared
    /// Orchid, each at its own owner's base, and nothing else.
    /// </summary>
    public static void AssertForwardChain(IEnumerable<string> rawPageBodies, string eastBase, string westBase)
    {
        IReadOnlyList<NameWalkthroughWitness.Entry> entries = NameWalkthroughWitness.Read(rawPageBodies);
        entries.ShouldAllBe(e => e.Mode == "match", "Every entry must be a match.");
        ShouldBeTheObservationsOfTheSharedPatients(entries, ReferenceSeedCorpus.All(eastBase.TrimEnd('/'), westBase.TrimEnd('/')), eastBase, westBase, "match");
    }

    /// <summary>
    /// A token OR list on <paramref name="parameter"/> (<c>_id</c> or <c>code</c>) of <paramref name="type"/>: the arms must be
    /// three distinct values the seeds witness (each with an exclusive positive, and every owner with an excluded control), then as matches, exactly
    /// every committed resource of that type on either owner that holds any arm, each at its own owner's base, and nothing else.
    /// </summary>
    public static void AssertTokenList(IEnumerable<string> rawPageBodies, string type, string parameter, IReadOnlyCollection<string> arms, string eastBase, string westBase)
    {
        string[] owners = [eastBase.TrimEnd('/'), westBase.TrimEnd('/')];
        AssertTokenList(rawPageBodies, type, parameter, arms, ReferenceSeedCorpus.All(owners[0], owners[1]), owners);
    }

    /// <summary>
    /// <see cref="AssertTokenList(IEnumerable{string}, string, string, IReadOnlyCollection{string}, string, string)"/> over the
    /// given <paramref name="seeds"/> and the configured <paramref name="owners"/> (real bases), which the arms are checked against.
    /// </summary>
    internal static void AssertTokenList(
        IEnumerable<string> rawPageBodies, string type, string parameter, IReadOnlyCollection<string> arms, IReadOnlyList<SeededResource> seeds, IReadOnlyList<string> owners)
    {
        AssertArmsAreWitnessed(seeds, owners, type, parameter, arms);
        AssertEntries(
            rawPageBodies,
            seeds.Where(r => r.Type == type && Holds(r, parameter, arms)).Select(r => ("match", r.FullUrl)),
            seeds,
            $"{type}?{parameter}={string.Join(',', arms)}");
    }

    // The expectation is derived from the same seeds as the response, so a typo in an arm shrinks both and the comparison alone
    // cannot see the arm dropped. Each arm must therefore be witnessed first: three alternatives as written (spec section 7.5),
    // all distinct, and for each a resource that holds it and no other arm (an exclusive positive) on every configured owner,
    // for an _id as for a code, since the committed seeds hold every arm on both owners. A list whose arm one owner lacks would
    // otherwise be judged by the other owner's rows alone. The owners are the configured ones, not those the rows happen to
    // name, so an owner with no rows fails. Every configured owner must also store a row of the type that holds none of the arms
    // (an excluded control), or a list that matched every stored row would pass. This rule is for the token lists only: the
    // owner-specific ids of _include and _has go through AssertInclude and AssertHas, not here.
    private static void AssertArmsAreWitnessed(IReadOnlyList<SeededResource> all, IReadOnlyList<string> owners, string type, string parameter, IReadOnlyCollection<string> arms)
    {
        const int Alternatives = 3;
        arms.Count.ShouldBe(Alternatives, $"{type}.{parameter} must be tested with {Alternatives} alternatives as written.");
        arms.Distinct(StringComparer.Ordinal).Count().ShouldBe(Alternatives, $"{type}.{parameter} must be tested at {Alternatives} distinct arms.");
        foreach (string owner in owners)
        {
            all.Any(r => r.Owner == owner && r.Type == type && !Holds(r, parameter, arms))
                .ShouldBeTrue($"{type}.{parameter} has no excluded control on {owner}: no stored {type} holds none of the arms.");
        }
        foreach (string arm in arms)
        {
            string[] others = [.. arms.Where(a => a != arm)];
            foreach (string owner in owners)
            {
                all.Any(r => r.Owner == owner && r.Type == type && Holds(r, parameter, [arm]) && !Holds(r, parameter, others))
                    .ShouldBeTrue($"{type}.{parameter} arm '{arm}' has no exclusive positive on {owner}.");
            }
        }
    }

    private static bool Holds(SeededResource resource, string parameter, IReadOnlyCollection<string> arms) =>
        parameter == "_id" ? arms.Contains(resource.Id) : resource.Codes.Any(arms.Contains);

    /// <summary>
    /// <c>Observation?_id=…&amp;_include=Observation:subject:Patient</c> (paged): across the run, as matches, exactly the committed
    /// Observations with those ids on either owner, each once; and on every page, as includes, exactly the Patients that page's
    /// own matches' subjects resolve to (a relative subject on its own owner, an absolute one on the owner it names), each once
    /// on the page, at its owner's base. Includes are judged per page (spec section 7.6), so a Patient on a page whose matches do
    /// not name it fails, and one correctly included on two pages passes. No page may hold more than
    /// <paramref name="matchesPerPage"/> matches, and the matches must fill exactly the pages that size implies.
    /// </summary>
    public static void AssertInclude(IEnumerable<string> rawPageBodies, IReadOnlyCollection<string> ids, int matchesPerPage, string eastBase, string westBase)
    {
        string search = $"Observation?_id={string.Join(',', ids)}&_include=Observation:subject:Patient";
        IReadOnlyList<SeededResource> seeds = ReferenceSeedCorpus.All(eastBase.TrimEnd('/'), westBase.TrimEnd('/'));
        Dictionary<string, SeededResource> observations = seeds
            .Where(r => r.Type == "Observation" && ids.Contains(r.Id)).ToDictionary(r => r.FullUrl, StringComparer.Ordinal);
        IReadOnlyList<NameWalkthroughWitness.Entry>[] pages = [.. rawPageBodies.Select(body => NameWalkthroughWitness.Read([body]))];

        string[] matches = [.. pages.SelectMany(page => page).Where(e => e.Mode == "match").Select(e => e.FullUrl).Order(StringComparer.Ordinal)];
        string[] expected = [.. observations.Keys.Order(StringComparer.Ordinal)];
        expected.ShouldNotBeEmpty($"The committed seeds must hold matches for {search}.");
        matches.ShouldBe(expected, Case.Sensitive, $"{search} must match exactly the committed Observations, each once, at its owner's base.");

        // The page size is part of the request: a page holding more matches than asked for, or fewer pages with matches than the
        // size implies, means the split the per-page rule needs never happened (a trailing page without matches is allowed).
        int matchPages = pages.Count(page => page.Any(e => e.Mode == "match"));
        matchPages.ShouldBe((expected.Length + matchesPerPage - 1) / matchesPerPage, $"{search} with at most {matchesPerPage} match(es) per page must put its {expected.Length} matches on exactly that many pages.");
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i].Count(e => e.Mode == "match").ShouldBeLessThanOrEqualTo(matchesPerPage, $"Page {i + 1} of {search} holds more than {matchesPerPage} match(es).");
        }

        for (int i = 0; i < pages.Length; i++)
        {
            string[] pageMatches = [.. pages[i].Where(e => e.Mode == "match").Select(e => e.FullUrl)];
            string[] want = [.. pageMatches.Select(url => observations[url].SubjectUrl!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            pages[i].Where(e => e.Mode != "match" && e.Mode != "include").ShouldBeEmpty($"Page {i + 1} of {search} holds an entry that is neither a match nor an include.");
            pages[i].Where(e => e.Mode == "include").Select(e => e.FullUrl).Order(StringComparer.Ordinal)
                .ShouldBe(want, Case.Sensitive, $"Page {i + 1} of {search} must include exactly the Patients its own matches ({string.Join(", ", pageMatches)}) name, each once.");
            AssertBodies(pages[i], seeds, search);
        }
    }

    /// <summary>
    /// <c>Patient?_has:Observation:subject:</c><paramref name="parameter"/><c>=</c><paramref name="values"/>: as matches, exactly the
    /// committed Patients, on either owner, that some committed Observation holding any of the <paramref name="values"/> (as
    /// <c>_id</c> or <c>code</c>) names, resolving each subject as the owner storing the Observation does: a relative subject on
    /// that owner, an absolute one on the owner it names. With an <c>_id</c> list that spans owners, passing <c>_has</c> through
    /// to each shard cannot produce this owner-qualified result, and the witness fails it.
    /// </summary>
    public static void AssertHas(IEnumerable<string> rawPageBodies, string parameter, IReadOnlyCollection<string> values, string eastBase, string westBase)
    {
        IReadOnlyList<SeededResource> all = ReferenceSeedCorpus.All(eastBase.TrimEnd('/'), westBase.TrimEnd('/'));
        HashSet<string> named = [.. all.Where(r => r.Type == "Observation" && Holds(r, parameter, values)).Select(r => r.SubjectUrl!)];
        AssertEntries(
            rawPageBodies,
            all.Where(r => r.Type == "Patient" && named.Contains(r.FullUrl)).Select(r => ("match", r.FullUrl)),
            all,
            $"Patient?_has:Observation:subject:{parameter}={string.Join(',', values)}");
    }

    // Exactly the expected (mode, fullUrl) pairs, each once, each with the seeded resource's identity; a non-empty expectation,
    // so a search whose seeds went missing cannot pass vacuously.
    private static void AssertEntries(IEnumerable<string> rawPageBodies, IEnumerable<(string Mode, string FullUrl)> expected, IReadOnlyList<SeededResource> seeds, string search)
    {
        string[] want = [.. expected.Select(e => $"{e.Mode} {e.FullUrl}").Order(StringComparer.Ordinal)];
        want.ShouldNotBeEmpty($"The committed seeds must hold matches for {search}.");
        IReadOnlyList<NameWalkthroughWitness.Entry> entries = NameWalkthroughWitness.Read(rawPageBodies);
        entries.Select(e => $"{e.Mode} {e.FullUrl}").Order(StringComparer.Ordinal)
            .ShouldBe(want, Case.Sensitive, $"{search} must return exactly the committed entries, each once, at its owner's base.");
        AssertBodies(entries, seeds, search);
    }

    // Each entry's body names the seeded resource behind its URL: its resourceType and id, and for a Patient its seeded given
    // name, which is what tells east's Patient/dup (Eli) from west's (Gus). Only that identity is compared, not the rest of the
    // body. An entry without a resource reads as empty and fails. The URLs were compared first, so a URL no seed holds fails
    // here too.
    private static void AssertBodies(IEnumerable<NameWalkthroughWitness.Entry> entries, IReadOnlyList<SeededResource> seeds, string search)
    {
        Dictionary<string, SeededResource> byUrl = seeds.ToDictionary(r => r.FullUrl, StringComparer.Ordinal);
        foreach (NameWalkthroughWitness.Entry entry in entries)
        {
            byUrl.TryGetValue(entry.FullUrl, out SeededResource? seed).ShouldBeTrue($"{search}: {entry.FullUrl} is not a committed resource.");
            (entry.ResourceType, entry.Id).ShouldBe((seed!.Type, seed.Id), $"{search}: the body of {entry.FullUrl} must be that resource's resourceType and id.");
            if (seed.Given is not null)
            {
                entry.Given.ShouldBe(seed.Given, $"{search}: the body of {entry.FullUrl} must carry that owner's given name.");
            }
        }
    }

    // Owner-qualified: each full URL is its owner's base, /Observation/, and the resource's own id.
    private static void ShouldBeTheObservationsOfTheSharedPatients(
        IReadOnlyCollection<NameWalkthroughWitness.Entry> entries, IReadOnlyList<SeededResource> seeds, string eastBase, string westBase, string mode)
    {
        entries.ShouldAllBe(e => e.ResourceType == "Observation" && e.FullUrl.EndsWith("/Observation/" + e.Id, StringComparison.Ordinal), $"Every {mode} entry must be an Observation at its own id.");
        entries.Select(e => e.FullUrl).OrderBy(u => u, StringComparer.Ordinal).ShouldBe(
            ReferenceSeedCorpus.ObservationsOfTheSharedPatients(eastBase.TrimEnd('/'), westBase.TrimEnd('/')).OrderBy(u => u, StringComparer.Ordinal),
            $"The {mode} entries must be exactly the committed Observations naming either Orchid, each once, at its owner's base.");
        AssertBodies(entries, seeds, $"the {mode} entries");
    }
}
