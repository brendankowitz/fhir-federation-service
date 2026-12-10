using System.Net;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The stock prototype catalog admits no reference-path search: <c>_include</c>, <c>_revinclude</c>, a chained parameter and
/// <c>_has</c> over a reference are all refused. This is the pre-certification baseline; the reference-path admission work
/// will change these refusals, and these cases should then be updated with it.
/// </summary>
public sealed class PrototypeCatalogReferencePathTests
{
    public static TheoryData<string> ReferencePathSearches => new()
    {
        "/Observation?_include=Observation:subject:Patient",
        "/Patient?_revinclude=Observation:subject",
        "/Observation?subject:Patient.name=Orchid",
        "/Patient?_has:Observation:subject:code=oracle-code",
    };

    /// <summary>
    /// Today the stock catalog refuses each reference-path search with <c>400 not-supported</c> before any owner is called.
    /// This is the pre-certification baseline that the reference-path admission work will change.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReferencePathSearches))]
    public async Task ReferencePathSearch_IsRefusedBeforeOwnerIo_UntilReferencePathsAreCertified(string search)
    {
        await using var rig = new CatalogBackendRig();
        using SearchHost host = rig.Start();
        await host.WaitForReadinessAsync();
        int eastBefore = rig.Owners.East.Requests.Count;
        int westBefore = rig.Owners.West.Requests.Count;

        SearchResult refused = await host.GetAsync(search, host.Token());

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("not-supported");
        rig.Owners.East.Requests.Count.ShouldBe(eastBefore);
        rig.Owners.West.Requests.Count.ShouldBe(westBefore);
    }
}
