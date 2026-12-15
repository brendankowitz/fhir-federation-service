using System.Net;
using Ignixa.Federation.Tests.Integration.Adapters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The committed native seeds (<c>seeds/collision</c> and the reference supplement <c>seeds/reference</c>), loaded as
/// <c>deploy/prototype/shards/start.py</c> loads them, into scripted owners behind the stock catalog <c>Program</c>: they meet
/// the reference-path and token witness rules, so admission certifies <c>_revinclude</c>, the distributed forward chain, token
/// OR lists, <c>_include</c> and the distributed <c>_has</c>, and the exact requests the opt-in native run makes return exactly
/// the entries it expects. The scripted owners are not native
/// engines: this proves the seeds meet the rules, not how a native engine answers them.
/// </summary>
public sealed class CommittedReferenceSeedTests
{
    [Fact]
    public async Task TheCommittedSeeds_CertifyTheReferencePaths_AndTheNativeRequestsReturnTheExpectedEntries()
    {
        await using var rig = new CatalogBackendRig();
        var world = new ReferenceWitnessWorld(rig.Owners.East, rig.Owners.West);
        ReferenceSeedCorpus.Seed(world);
        rig.Owners.Override = world.Answer;
        using var logs = new CapturedLogs();
        using SearchHost host = rig.Start(setup => setup.ConfigureServices = services => services.AddSingleton<ILoggerProvider>(logs));
        string east = rig.Owners.East.BaseUrl;
        string west = rig.Owners.West.BaseUrl;

        await ReferencePathRun.RunAsync(host, logs, east, west, receipts: null, TestContext.Current.CancellationToken);

        logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning && e.Category.Contains("PrototypeBackendCatalog", StringComparison.Ordinal));
        NameWalkthroughWitness.AssertExactlyTheTwoDups(await ReadPagesAsync(host, "/Patient?name=Orchid&_count=1"), east, west);

        // The seeds witness token lists on every owner, so the host keeps the full view: no line narrows it to the reference
        // view without token OR lists, _include or _has (RunAsync also fails fast on one).
        logs.Entries.ShouldNotContain(e => e.Message.Contains("without token OR lists", StringComparison.Ordinal));
    }

    /// <summary>
    /// The control: the collision corpus alone stores only relative and cross-owner references to <c>Patient/dup</c>, so the
    /// witness set is incomplete and the host keeps the Patient view. The supplement is what the reference paths need.
    /// </summary>
    [Fact]
    public async Task TheCollisionCorpusAlone_KeepsThePatientView()
    {
        await using var rig = new CatalogBackendRig();
        var world = new ReferenceWitnessWorld(rig.Owners.East, rig.Owners.West);
        ReferenceSeedCorpus.Seed(world, supplement: false);
        rig.Owners.Override = world.Answer;
        using var logs = new CapturedLogs();
        using SearchHost host = await rig.StartAdmittedAsync(logs);

        (string Category, LogLevel Level, string Message) fallback = await logs.WaitForAsync(e => e.Message.Contains("without Observation reference paths", StringComparison.Ordinal));

        fallback.Level.ShouldBe(LogLevel.Information);
        fallback.Message.ShouldContain("missing own-absolute");
        (await host.GetAsync("/Patient?name=Orchid&_revinclude=Observation:subject&_count=3", host.Token())).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // Every page's raw Bundle, following next to the end.
    private static async Task<IReadOnlyList<string>> ReadPagesAsync(SearchHost host, string search)
    {
        var pages = new List<string>();
        string? next = search;
        while (next is not null)
        {
            SearchResult page = await host.GetAsync(next, host.Token());
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            pages.Add(page.Body);
            pages.Count.ShouldBeLessThanOrEqualTo(20, search);
            next = page.Link("next") is { } link ? SearchHost.ToLocal(link) : null;
        }

        return pages;
    }
}
