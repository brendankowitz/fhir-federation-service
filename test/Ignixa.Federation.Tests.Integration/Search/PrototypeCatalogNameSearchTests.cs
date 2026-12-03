using System.Net;
using Ignixa.Federation.Shards.UnitTests.Http;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The stock prototype catalog admits Patient <c>name</c>: the developer-guide walkthrough <c>Patient?name=Orchid&amp;_count=1</c>
/// is served over both owners and pages through <c>next</c>, while a Patient search parameter the catalog does not admit
/// (<c>family</c>) is still refused.
/// </summary>
public sealed class PrototypeCatalogNameSearchTests
{
    private const string Search = "/Patient?name=Orchid&_count=1";
    private const string SearchTarget = "/fhir/Patient?name=Orchid&_count=1";

    // The owners hold the same id, so only the version and the owner-qualified URL tell the two apart.
    private const string EastVersion = "east-v";
    private const string WestVersion = "west-v";

    [Fact]
    public async Task NameSearch_IsServedFromBothOwners_AndPagesThroughNext()
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) =>
        {
            if (request.Target != SearchTarget)
            {
                return null;
            }

            string version = ReferenceEquals(server, rig.Owners.East) ? EastVersion : WestVersion;
            return ScriptedResponse.Json(Searchsets.Page(
                server.BaseUrl + request.Target["/fhir".Length..],
                null,
                null,
                Searchsets.Entry(Searchsets.Patient("dup", version))));
        };
        using SearchHost host = rig.Start();
        await host.WaitForReadinessAsync();

        SearchResult first = await host.GetAsync(Search, host.Token());

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        (string FullUrl, string Resource) firstEntry = first.Entries.ShouldHaveSingleItem();
        string next = first.Link("next").ShouldNotBeNull();

        SearchResult second = await host.GetAsync(SearchHost.ToLocal(next), host.Token());

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        (string FullUrl, string Resource) secondEntry = second.Entries.ShouldHaveSingleItem();
        string[] versions = [firstEntry.Resource, secondEntry.Resource];
        versions.ShouldContain(r => r.Contains(EastVersion, StringComparison.Ordinal));
        versions.ShouldContain(r => r.Contains(WestVersion, StringComparison.Ordinal));
        firstEntry.FullUrl.ShouldNotBe(secondEntry.FullUrl);
        // Each entry's URL is the address of the owner that holds that version.
        (firstEntry.Resource.Contains(EastVersion, StringComparison.Ordinal) ? rig.Owners.East : rig.Owners.West).BaseUrl
            .ShouldBe(firstEntry.FullUrl[..^"/Patient/dup".Length]);
        new[] { firstEntry.FullUrl, secondEntry.FullUrl }
            .ShouldBe([rig.Owners.East.BaseUrl + "/Patient/dup", rig.Owners.West.BaseUrl + "/Patient/dup"], ignoreOrder: true);
        rig.Owners.East.Requests.ShouldContain(r => r.Target == SearchTarget);
        rig.Owners.West.Requests.ShouldContain(r => r.Target == SearchTarget);
    }

    [Fact]
    public async Task FamilySearch_IsStillRefused_BeforeAnyOwnerIo()
    {
        await using var rig = new CatalogBackendRig();
        using SearchHost host = rig.Start();
        await host.WaitForReadinessAsync();
        int eastBefore = rig.Owners.East.Requests.Count;
        int westBefore = rig.Owners.West.Requests.Count;

        SearchResult refused = await host.GetAsync("/Patient?family=Orchid&_count=1", host.Token());

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        refused.IssueCode.ShouldBe("not-supported");
        rig.Owners.East.Requests.Count.ShouldBe(eastBefore);
        rig.Owners.West.Requests.Count.ShouldBe(westBefore);
    }
}
