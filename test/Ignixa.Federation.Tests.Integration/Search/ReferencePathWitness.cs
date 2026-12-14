using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// What counts as a correct run of the two certified reference paths over the committed seeds, read from the raw gateway
/// Bundle pages (<see cref="NameWalkthroughWitness.Read"/>): the same rule for the scripted owners offline and for the opt-in
/// native run. Full URLs compare as strings, so a relative, versioned or other-owner URL fails, as does a missing, extra or
/// repeated entry, or an entry in the wrong search mode.
/// </summary>
internal static class ReferencePathWitness
{
    /// <summary>
    /// <c>Patient?name=Orchid&amp;_revinclude=Observation:subject</c>: exactly the two shared Orchids as matches, and as includes
    /// exactly every committed Observation that names either of them, each at its own owner's base.
    /// </summary>
    public static void AssertRevInclude(IEnumerable<string> rawPageBodies, string eastBase, string westBase)
    {
        IReadOnlyList<NameWalkthroughWitness.Entry> entries = NameWalkthroughWitness.Read(rawPageBodies);
        entries.Where(e => e.Mode == "match").Select(e => (e.FullUrl, e.ResourceType, e.Id)).OrderBy(e => e.FullUrl, StringComparer.Ordinal).ShouldBe(
            new[] { eastBase, westBase }.Select(b => (FullUrl: NameWalkthroughWitness.DupUrl(b), ResourceType: "Patient", Id: ReferenceSeedCorpus.SharedId)).OrderBy(e => e.FullUrl, StringComparer.Ordinal),
            "The matches must be exactly the two Orchids, at their owners' canonical URLs.");
        NameWalkthroughWitness.Entry[] includes = [.. entries.Where(e => e.Mode == "include")];
        ShouldBeTheObservationsOfTheSharedPatients(includes, eastBase, westBase, "include");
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
        ShouldBeTheObservationsOfTheSharedPatients(entries, eastBase, westBase, "match");
    }

    // Owner-qualified: each full URL is its owner's base, /Observation/, and the resource's own id.
    private static void ShouldBeTheObservationsOfTheSharedPatients(
        IReadOnlyCollection<NameWalkthroughWitness.Entry> entries, string eastBase, string westBase, string mode)
    {
        entries.ShouldAllBe(e => e.ResourceType == "Observation" && e.FullUrl.EndsWith("/Observation/" + e.Id, StringComparison.Ordinal), $"Every {mode} entry must be an Observation at its own id.");
        entries.Select(e => e.FullUrl).OrderBy(u => u, StringComparer.Ordinal).ShouldBe(
            ReferenceSeedCorpus.ObservationsOfTheSharedPatients(eastBase.TrimEnd('/'), westBase.TrimEnd('/')).OrderBy(u => u, StringComparer.Ordinal),
            $"The {mode} entries must be exactly the committed Observations naming either Orchid, each once, at its owner's base.");
    }
}
