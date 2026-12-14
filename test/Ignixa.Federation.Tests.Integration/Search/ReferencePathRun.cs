using System.Net;
using System.Text;
using System.Text.Json;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Search.NativePrototypeHost;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// One run of the two certified reference paths over the committed seeds against a started catalog host: admission must
/// certify (a Patient view or a refusal fails with the catalog's own logged reason), the host's <c>/metadata</c> must publish
/// the Observation reference view, <c>Patient?name=Orchid&amp;_revinclude=Observation:subject&amp;_count=3</c> and
/// <c>Observation?subject:Patient.name=Orchid</c> must return exactly the entries <see cref="ReferencePathWitness"/> expects,
/// and <c>_include=Observation:subject:Patient</c> and the distributed <c>_has</c> must be refused with 400 not-supported. The opt-in native test runs it over native
/// shards; <see cref="CommittedReferenceSeedTests"/> runs the identical procedure over scripted owners.
/// </summary>
internal static class ReferencePathRun
{
    private const string RevInclude = "/Patient?name=Orchid&_revinclude=Observation:subject&_count=3";
    private const string ForwardChain = "/Observation?subject:Patient.name=Orchid";
    private const int MaxPages = 20;

    // The certification run's own deadline is four minutes; readiness is waited for a little longer.
    private static readonly TimeSpan AdmissionWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Waits for admission and requires it to certify, then runs both reference paths and the two refusals, writing receipts
    /// when <paramref name="receipts"/> names a directory.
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
        // Observation reference view. The catalog logs no line for a certified run, only the lookup forms it measured.
        await WaitForAdmissionAsync(host, logs, receipts, cancellationToken);
        SearchResult metadata = await host.GetAsync("/metadata", token: null);
        await WriteAsync(receipts, "metadata.json", Receipt("/metadata", metadata), cancellationToken);
        metadata.StatusCode.ShouldBe(HttpStatusCode.OK);
        ShouldPublishTheReferenceView(metadata.Json);

        // 2. _revinclude: the two Orchids as matches, every Observation naming either as owner-qualified includes.
        IReadOnlyList<string> revInclude = await ReadPagesAsync(host, RevInclude, "revinclude", receipts, cancellationToken);
        ReferencePathWitness.AssertRevInclude(revInclude, eastBase, westBase);

        // 3. The distributed forward chain: the same Observations, as matches.
        IReadOnlyList<string> chain = await ReadPagesAsync(host, ForwardChain, "forward-chain", receipts, cancellationToken);
        ReferencePathWitness.AssertForwardChain(chain, eastBase, westBase);

        // 4. Neither _include nor the distributed _has is certified (they send token OR lists): both are refused as
        // capabilities the host does not have (not-supported), never as a malformed request (invalid). The include is typed,
        // so the refusal is not Core's separate rule against an untyped polymorphic include; _has is typed by the Patient
        // it is searched on.
        foreach ((string file, string search, string reason) in new[]
        {
            ("include.json", "/Observation?_include=Observation:subject:Patient", "the include is not supported on every shard"),
            ("has.json", "/Patient?_has:Observation:subject:code=oracle-code", "the chain is not supported"),
        })
        {
            SearchResult refused = await host.GetAsync(search, host.Token());
            await WriteAsync(receipts, file, Receipt(search, refused), cancellationToken);
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, search);
            refused.IssueCode.ShouldBe("not-supported", refused.Body);
            refused.Json.GetProperty("issue")[0].GetProperty("diagnostics").GetString().ShouldNotBeNull().ShouldContain(reason, Case.Sensitive, refused.Body);
        }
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

    // The catalog's Patient-view or refusal line, if it logged one.
    private static string? FirstUncertified(CapturedLogs logs) =>
        logs.Entries.Select(e => e.Message).FirstOrDefault(m =>
            m.Contains("without Observation reference paths", StringComparison.Ordinal) || m.Contains("admission refused", StringComparison.Ordinal));

    // The certified view: Observation is published, and Patient publishes the Observation:subject reverse include.
    private static void ShouldPublishTheReferenceView(JsonElement statement)
    {
        JsonElement[] resources = [.. statement.GetProperty("rest")[0].GetProperty("resource").EnumerateArray()];
        resources.Select(r => r.GetProperty("type").GetString()).ShouldContain("Observation");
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
