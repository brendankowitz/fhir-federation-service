using Ignixa.Federation.Shards.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// Which advertised <c>searchInclude</c> values a prototype projection keeps (design spec §9.1). The full view keeps the typed
/// subject include for a shard that declares it or, explicitly and with the exact spelling, the untyped one, and publishes
/// only the typed value; nothing else qualifies, and the reference view keeps no Observation include at all.
/// </summary>
public sealed class ProjectedResourceTests
{
    private const string Typed = "Observation:subject:Patient";
    private const string Untyped = "Observation:subject";

    public static TheoryData<string[], string[]> FullViewDeclarations => new()
    {
        { [Typed], [Typed] },
        { [Untyped], [Typed] },
        { [Untyped, Typed], [Typed] },
        { [Typed, Untyped], [Typed] },
        { [Untyped, "Observation:*"], [Typed] },
        { ["*", Untyped], [Typed] },
        // Wildcards never reach evidence (the reader drops them), and the rule does not accept them either.
        { ["*", "Observation:*", "Observation:subject:*"], [] },
        { [], [] },
        { ["Observation:performer"], [] },
        { ["Observation:subject:Group"], [] },
        { ["Observation:Subject"], [] },
        { ["OBSERVATION:subject"], [] },
        { ["observation:subject"], [] },
        { ["Observation:subject:patient"], [] },
        { ["Observation:subject:PATIENT"], [] },
        { [" Observation:subject"], [] },
    };

    [Theory]
    [MemberData(nameof(FullViewDeclarations))]
    public void TheFullView_KeepsOnlyTheTypedInclude_ForATypedOrExactUntypedDeclaration(string[] advertised, string[] kept)
    {
        ProjectedResource observation = PrototypeReferenceCertification.FullSelection.Single(r => r.Type == ReferencePathTerms.ObservationType);

        observation.KeptIncludes(advertised).ShouldBe(kept);
    }

    [Fact]
    public void TheReferenceView_KeepsNoObservationInclude_WhateverIsDeclared()
    {
        ProjectedResource observation = PrototypeReferenceCertification.Selection.Single(r => r.Type == ReferencePathTerms.ObservationType);

        observation.KeptIncludes([Untyped, Typed]).ShouldBeEmpty();
    }
}
