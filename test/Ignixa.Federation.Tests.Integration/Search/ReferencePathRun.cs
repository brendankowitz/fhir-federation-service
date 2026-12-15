using System.Net;
using System.Text;
using System.Text.Json;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Search.NativePrototypeHost;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// One run of the certified reference paths over the committed seeds against a started catalog host: admission must
/// certify (a Patient view, a token-narrowed view or a refusal fails with the catalog's own logged reason), the host's
/// <c>/metadata</c> must publish the Observation reference view with the include typed only (<c>Observation:subject:Patient</c>
/// alone, never the untyped value or a wildcard; design spec §15, item 4), <c>Patient?name=Orchid&amp;_revinclude=Observation:subject&amp;_count=3</c>
/// and <c>Observation?subject:Patient.name=Orchid</c> must return exactly the entries <see cref="ReferencePathWitness"/> expects,
/// and, because the seeds witness token OR lists on every owner, one OR list of three alternatives per certified parameter
/// (Patient <c>_id</c>, Observation <c>_id</c> and <c>code</c>), a narrow <c>_include=Observation:subject:Patient</c> (paged exactly
/// one match per page, so each page's includes are checked against that page's matches, and once unpaged) and a narrow
/// distributed <c>_has</c> (an <c>_id</c> list of two Observations on different owners, the certification's reverse-chain shape) must be admitted with 200 and exactly the owner-qualified entries the seeds imply,
/// while a client's untyped <c>_include=Observation:subject</c> is refused with 400 not-supported. The opt-in native
/// test runs it over native shards; <see cref="CommittedReferenceSeedTests"/> runs the identical procedure over scripted owners.
/// </summary>
internal static class ReferencePathRun
{
    private const string RevInclude = "/Patient?name=Orchid&_revinclude=Observation:subject&_count=3";
    private const string ForwardChain = "/Observation?subject:Patient.name=Orchid";
    private const string TypedInclude = "Observation:subject:Patient";
    private const int MaxPages = 20;

    // Observation codes only the supplement's token rows hold, one per row: the OR list at the certified bound (three
    // alternatives).
    private static readonly string[] TokenCodes = ["tok-amber", "tok-basalt", "tok-coral"];

    // The certification run's own deadline is four minutes; readiness is waited for a little longer.
    private static readonly TimeSpan AdmissionWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Waits for admission and requires it to certify, then runs both reference paths, the token OR lists, and the narrow
    /// <c>_include</c> and <c>_has</c> requests, and checks the untyped include is refused, writing receipts when <paramref name="receipts"/> names a directory.
    /// </summary>
    /// <param name="host">A started catalog host whose logs <paramref name="logs"/> captures.</param>
    /// <param name="logs">The host's captured log entries.</param>
    /// <param name="eastBase">East's base URL, without a trailing slash.</param>
    /// <param name="westBase">West's base URL, without a trailing slash.</param>
    /// <param name="receipts">The receipts directory, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The test's token.</param>
    public static async Task RunAsync(SearchHost host, CapturedLogs logs, string eastBase, string westBase, string? receipts, CancellationToken cancellationToken)
    {
        // 1. Admission certifies: the host goes ready without a Patient-view or refusal line, and its /metadata publishes the
        // Observation reference view with the include typed only (design spec §15, item 4): Observation:subject:Patient alone,
        // whichever spelling the owners declared, never the untyped value or a wildcard. The catalog logs no line for a
        // certified run, only the lookup forms it measured.
        await WaitForAdmissionAsync(host, logs, receipts, cancellationToken);
        SearchResult metadata = await host.GetAsync("/metadata", token: null);
        await WriteAsync(receipts, "metadata.json", Receipt("/metadata", metadata), cancellationToken);
        metadata.StatusCode.ShouldBe(HttpStatusCode.OK);
        ShouldPublishTheTypedOnlyReferenceView(metadata.Json);

        // 2. _revinclude: the two Orchids as matches, every Observation naming either as owner-qualified includes.
        IReadOnlyList<string> revInclude = await ReadPagesAsync(host, RevInclude, "revinclude", receipts, cancellationToken);
        ReferencePathWitness.AssertRevInclude(revInclude, eastBase, westBase);

        // 3. The distributed forward chain: the same Observations, as matches.
        IReadOnlyList<string> chain = await ReadPagesAsync(host, ForwardChain, "forward-chain", receipts, cancellationToken);
        ReferencePathWitness.AssertForwardChain(chain, eastBase, westBase);

        // 4. The seeds witness token OR lists on every owner, so the lists, _include and the distributed _has are admitted. Each
        // request is narrow and deterministic: the receipts write every page, and a bare _include would return every Observation.
        // Token OR at the certified bound (three alternatives), one search per certified parameter.
        foreach ((string name, string search, string type, string parameter, string[] arms) in new[]
        {
            ("token-patient-id", "/Patient?_id=dup,ref-a,ref-b", "Patient", "_id", new[] { "dup", "ref-a", "ref-b" }),
            ("token-observation-id", "/Observation?_id=obs-dup,ref-a-rel,ref-b-rel", "Observation", "_id", new[] { "obs-dup", "ref-a-rel", "ref-b-rel" }),
            ("token-observation-code", $"/Observation?code={string.Join(',', TokenCodes)}", "Observation", "code", TokenCodes),
        })
        {
            ReferencePathWitness.AssertTokenList(await ReadPagesAsync(host, search, name, receipts, cancellationToken), type, parameter, arms, eastBase, westBase);
        }

        // _include, paged one match per page so the includes are judged per page. The three ids select three Observations: east's
        // tok-e-1 (a relative subject: east's tok-pat-east), west's tok-w-1 (relative: west's tok-pat-west) and west's
        // obs-dup-xref, whose absolute subject names east's Patient/dup. A server that ignores absolute references would
        // resolve that subject on west, so the cross-owner target is distinguishable from the two relative ones.
        string[] includedIds = ["tok-e-1", "tok-w-1", "obs-dup-xref"];
        IReadOnlyList<string> include = await ReadPagesAsync(
            host, $"/Observation?_id={string.Join(',', includedIds)}&_include=Observation:subject:Patient&_count=1", "include", receipts, cancellationToken);
        // _count=1 pages the three matches one per page; AssertInclude requires exactly that split.
        ReferencePathWitness.AssertInclude(include, includedIds, 1, eastBase, westBase);

        // The same _include unpaged (three matches on one page), so east's include fetch is _id=tok-pat-east,dup.
        IReadOnlyList<string> includeUnpaged = await ReadPagesAsync(
            host, $"/Observation?_id={string.Join(',', includedIds)}&_include=Observation:subject:Patient&_count=3", "include-unpaged", receipts, cancellationToken);
        ReferencePathWitness.AssertInclude(includeUnpaged, includedIds, 3, eastBase, westBase);

        // The distributed _has on the certification's reverse-chain shape: an _id list of two Observations on different owners.
        // east's tok-e-1 names east's tok-pat-east; west's obs-dup-xref names east's Patient/dup by absolute reference. The gateway
        // resolves both subjects at east and sends west nothing, so the answer is exactly east's two Patients. Per-shard
        // passthrough of _has cannot produce this owner-qualified result, and the witness fails it.
        string[] hasIds = ["tok-e-1", "obs-dup-xref"];
        IReadOnlyList<string> has = await ReadPagesAsync(host, $"/Patient?_has:Observation:subject:_id={string.Join(',', hasIds)}", "has", receipts, cancellationToken);
        ReferencePathWitness.AssertHas(has, "_id", hasIds, eastBase, westBase);

        // The untyped client include stays refused even though the owners may declare it: `subject` is polymorphic and Patient is
        // its only certified target. The gateway refuses it as it does every uncertified include, 400 with the not-supported code.
        const string untypedInclude = "/Observation?_id=tok-e-1&_include=Observation:subject";
        SearchResult untyped = await host.GetAsync(untypedInclude, host.Token());
        await WriteAsync(receipts, "untyped-include.json", Receipt(untypedInclude, untyped), cancellationToken);
        untyped.StatusCode.ShouldBe(HttpStatusCode.BadRequest, untyped.Body);
        untyped.IssueCode.ShouldBe("not-supported", untyped.Body);
    }
    // Waits for readiness, failing fast with the catalog's own reason when it keeps the Patient view or stays cold. Every
    // catalog line seen is written to admission.log either way.
    private static async Task WaitForAdmissionAsync(SearchHost host, CapturedLogs logs, string? receipts, CancellationToken cancellationToken)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        guard.CancelAfter(AdmissionWait);
        bool ready = false;
        try
        {
            while (!ready && FirstUncertified(logs) is null)
            {
                using HttpResponseMessage response = await host.Client.GetAsync(new Uri("/health/ready", UriKind.Relative), guard.Token);
                ready = response.IsSuccessStatusCode;
                if (!ready)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), guard.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Not ready within the wait: reported below with whatever the catalog logged.
        }

        string[] catalog = [.. logs.Entries.Where(e => e.Message.StartsWith("Prototype catalog", StringComparison.Ordinal)).Select(e => $"{e.Level}: {e.Message}")];
        await WriteAsync(receipts, "admission.log", string.Join('\n', catalog) + "\n", cancellationToken);
        if (FirstUncertified(logs) is { } reason)
        {
            Assert.Fail($"The reference paths were not certified on the native owners: {reason}");
        }

        ready.ShouldBeTrue($"The host was not ready within {AdmissionWait}; catalog log:\n{string.Join('\n', catalog)}");
        catalog.Count(line => line.Contains("lookup forms measured", StringComparison.Ordinal)).ShouldBe(2, string.Join('\n', catalog));
    }

    // The catalog's Patient-view, token-narrowing or refusal line, if it logged one.
    private static string? FirstUncertified(CapturedLogs logs) =>
        logs.Entries.Select(e => e.Message).FirstOrDefault(m =>
            m.Contains("without Observation reference paths", StringComparison.Ordinal)
            || m.Contains("without token OR lists, _include or _has", StringComparison.Ordinal)
            || m.Contains("admission refused", StringComparison.Ordinal));

    // The certified view: Observation is published with exactly the typed include (never the untyped value or a wildcard), and
    // Patient publishes the Observation:subject reverse include.
    internal static void ShouldPublishTheTypedOnlyReferenceView(JsonElement statement)
    {
        JsonElement[] resources = [.. statement.GetProperty("rest")[0].GetProperty("resource").EnumerateArray()];
        JsonElement observation = resources.Single(r => r.GetProperty("type").GetString() == "Observation");
        observation.TryGetProperty("searchInclude", out JsonElement includes).ShouldBeTrue(statement.GetRawText());
        includes.EnumerateArray().Select(v => v.GetString()).ShouldBe([TypedInclude], ignoreOrder: false, statement.GetRawText());
        JsonElement patient = resources.Single(r => r.GetProperty("type").GetString() == "Patient");
        patient.TryGetProperty("searchRevInclude", out JsonElement revIncludes).ShouldBeTrue(statement.GetRawText());
        revIncludes.EnumerateArray().Select(v => v.GetString()).ShouldContain("Observation:subject");
    }

    // Every page of a search, following next (bounded), with each raw page and the per-page (mode, fullUrl) list written to
    // receipts as they are read.
    private static async Task<IReadOnlyList<string>> ReadPagesAsync(
        SearchHost host, string search, string name, string? receipts, CancellationToken cancellationToken)
    {
        var pages = new List<string>();
        var entries = new StringBuilder();
        string requestLine = search;
        SearchResult page = await host.GetAsync(search, host.Token());
        while (true)
        {
            pages.Add(page.Body);
            await WriteAsync(receipts, $"{name}-page{pages.Count}.json", Receipt(requestLine, page), cancellationToken);
            page.StatusCode.ShouldBe(HttpStatusCode.OK, page.Body);
            entries.Append(System.Globalization.CultureInfo.InvariantCulture, $"page {pages.Count}\n");
            foreach (NameWalkthroughWitness.Entry entry in NameWalkthroughWitness.Read([page.Body]))
            {
                entries.Append(System.Globalization.CultureInfo.InvariantCulture, $"  ({entry.Mode}, {entry.FullUrl})\n");
            }

            await WriteAsync(receipts, $"{name}-entries.txt", entries.ToString(), cancellationToken);
            if (page.Link("next") is not { } next)
            {
                return pages;
            }

            pages.Count.ShouldBeLessThan(MaxPages, search);
            requestLine = SearchHost.ToLocal(next);
            page = await host.FollowAsync(next);
        }
    }
}
