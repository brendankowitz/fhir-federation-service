using System.Net;
using System.Text;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The ordinary <c>Program</c> activates proof-backed publication only for an explicit
/// <c>Federation:Backend:Mode=PrototypeCatalog</c>: then its state is genuinely cold, one hosted worker is the only
/// publisher, and a missing host section, invalid mode or missing source fails startup before any shard is contacted.
/// Without the setting every earlier path is unchanged, even when a source happens to be registered.
/// </summary>
public sealed class CatalogBackendHostTests
{
    private const string ModeKey = "Federation:Backend:Mode";
    private const string HostilePassthrough = "Hostile-Passthrough-Value-73";
    private const string HostileToken = "HostileToken73";
    private const string MalformedPrivate = "many-private-value";
    private const string PrototypeCatalog = "PrototypeCatalog";
    private const string Query = "/Patient?name=Orchid";
    private const string NotReady =
        """{"resourceType":"OperationOutcome","issue":[{"severity":"error","code":"transient","diagnostics":"Federation capabilities are not ready."}]}""";

    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModeAbsent_WithASourceRegistered_KeepsTheSeededPath_AndNeverRunsTheSource(bool hasOtherBackendSetting)
    {
        var source = new CapabilityPublicationWorkerTests.ScriptedAdmissions();
        using SearchHost host = SearchHost.Start(setup =>
        {
            if (hasOtherBackendSetting)
            {
                setup.Settings["Federation:Backend:Other"] = "unused";
            }

            setup.ConfigureServices = services => services.AddSingleton<ICapabilityAdmissionSource>(source);
        });

        (await host.GetAsync(Query)).StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Services.GetService<IFederationCapabilityPublisher>().ShouldNotBeNull();
        Workers(host).ShouldBeEmpty();
        source.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ModeAbsent_ConfiguredColdHost_StaysColdUntilAManualPublication_WithASourceRegistered()
    {
        var source = new CapabilityPublicationWorkerTests.ScriptedAdmissions();
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Capabilities = null;
            setup.WaitForReadiness = false;
            setup.ConfigureServices = services => services.AddSingleton<ICapabilityAdmissionSource>(source);
        });

        SearchResult cold = await host.GetAsync(Query);
        cold.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        cold.Body.ShouldBe(NotReady);

        host.Services.GetRequiredService<IFederationCapabilityPublisher>().Publish(SearchWorld.Capabilities());
        (await host.GetAsync(Query)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Workers(host).ShouldBeEmpty();
        source.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ModeAbsent_UnconfiguredHost_IsStillAnUnconfiguredHost_WithASourceRegistered()
    {
        var source = new CapabilityPublicationWorkerTests.ScriptedAdmissions();
        using SearchHost host = SearchHost.Start(setup =>
        {
            setup.Unconfigure();
            setup.Capabilities = null;
            setup.WaitForReadiness = false;
            setup.ConfigureServices = services => services.AddSingleton<ICapabilityAdmissionSource>(source);
        });

        (await host.GetAsync("/health/live", token: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync(Query, token: null)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        host.Services.GetService<IFederationCapabilityPublisher>().ShouldBeNull();
        Workers(host).ShouldBeEmpty();
        source.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task CatalogMode_StartsColdAndNeverResolvesTheSeed_UntilTheWorkerAdmits_ThenWithdrawsAndReadmits()
    {
        var source = new CapabilityPublicationWorkerTests.ScriptedAdmissions();
        var evidence = new CapabilityPublicationWorkerTests.ProofEvidence();
        var clock = new CapabilityPublicationWorkerTests.StepClock(due => due == OneSecond);
        int seedResolutions = 0;

        // Program composes the real backend over the rig's prototype rows; the scripted source and transport registered
        // after it take precedence, and admitted views use the registry those rows configure.
        await using var rig = new CatalogBackendRig();
        SearchCapabilities Admitted() => SearchWorld.Capabilities(registry: rig.Registry);
        using SearchHost host = rig.Start(setup =>
        {
            setup.RegisterTransport = true;
            setup.Time = clock;
            setup.ConfigureServices = services =>
            {
                services.AddSingleton<ICapabilityAdmissionSource>(source);
                services.AddSingleton(_ =>
                {
                    Interlocked.Increment(ref seedResolutions);
                    return SearchWorld.Capabilities();
                });
            };
        });

        try
        {
            // Cold while the first probe is pending, with the registered seed never resolved and no shard contacted.
            CapabilityPublicationWorkerTests.Probe first = await source.NextAsync();
            await AssertColdAsync(host);
            seedResolutions.ShouldBe(0);

            // An admission warms the host; the worker then waits its fixed one-second cadence on the injected clock.
            first.Release(evidence.Admit(Admitted()));
            CapabilityPublicationWorkerTests.StepTimer wait = await clock.NextWaitAsync();
            wait.Due.ShouldBe(OneSecond);
            await host.WaitForReadinessAsync();
            (await host.GetAsync(Query)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await host.GetAsync("/metadata", token: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
            evidence.Commits.ShouldBe(1);

            // Replaced evidence is cold for every request at once; the worker then withdraws and probes again.
            evidence.Replace();
            await AssertColdAsync(host);
            wait.Fire();
            CapabilityPublicationWorkerTests.Probe second = await source.NextAsync();
            host.Services.GetRequiredService<PrimarySearchState>().Current.ShouldBeNull();
            await AssertColdAsync(host);

            // A refusal is paced by the same cadence, and a fresh admission recovers.
            second.Release(null);
            wait = await clock.NextWaitAsync();
            wait.Due.ShouldBe(OneSecond);
            await AssertColdAsync(host);
            wait.Fire();
            (await source.NextAsync()).Release(evidence.Admit(Admitted()));
            await clock.NextWaitAsync();
            await host.WaitForReadinessAsync();
            (await host.GetAsync(Query)).StatusCode.ShouldBe(HttpStatusCode.OK);

            seedResolutions.ShouldBe(0);
            source.Calls.ShouldBe(3);
            evidence.Commits.ShouldBe(2);
            host.Services.GetService<IFederationCapabilityPublisher>().ShouldBeNull();
            Workers(host).Count.ShouldBe(1);
        }
        finally
        {
            source.Close();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("prototypecatalog")]
    [InlineData("PrototypeCatalog ")]
    [InlineData("Static")]
    public void CatalogMode_WithABlankOrInvalidMode_FailsStartupBeforeAnyShardIsContacted(string mode) =>
        AssertFailsStartup(ModeKey, mode, "Federation:Backend:Mode", setup => { });

    [Theory]
    [MemberData(nameof(InvalidPolicies))]
    public async Task CatalogMode_WithAnInvalidFederationPolicy_FailsStartupBeforeAnyAdmissionOrOwnerCall(string key, string value)
    {
        var source = new CapabilityPublicationWorkerTests.ScriptedAdmissions();
        var shards = new ScriptedShards();

        string text = await AssertStartFailsAsync(catalog: true, key, value, source, shards);

        text.ShouldContain(key);
        AssertNoValueEchoed(text);
        source.Calls.ShouldBe(0);
        shards.Calls.Count.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(InvalidPolicies))]
    public async Task ConfiguredColdHost_WithAnInvalidFederationPolicy_FailsStartupInsteadOfAtPublication(string key, string value)
    {
        var shards = new ScriptedShards();

        string text = await AssertStartFailsAsync(catalog: false, key, value, new CapabilityPublicationWorkerTests.ScriptedAdmissions(), shards);

        text.ShouldContain(key);
        AssertNoValueEchoed(text);
        shards.Calls.Count.ShouldBe(0);
    }

    public static TheoryData<string, string> InvalidPolicies() => new()
    {
        { "Federation:Limits:Callers:MaxConcurrentRequests", "0" },
        { "Federation:Limits:Callers:RequestsPerMinute", "-1" },
        { "Federation:Limits:Callers:Burst", MalformedPrivate },
        { "Federation:Limits:Callers:MaxConcurrentRequestsTotal", "0" },
        { "Federation:Limits:MaxPageSize", "0" },
        { "Federation:Limits:MaxPageSize", "101" },
        { "Federation:Limits:MaxPageSize", MalformedPrivate },
        { "Federation:Limits:MaxChainKeys", "-1" },
        { "Federation:Timeouts:ChainSubquery", "00:05:00" },
        { "Federation:Tokens:SlidingLifetime", "02:00:00" },
        { "Federation:ChainResolution:Passthrough:0", HostilePassthrough },

        // A malformed value shaped like the binder's own message: only the real path may be reported.
        { "Federation:Limits:MaxPageSize", $"x' at '{HostileToken}' to type 'y'." },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CatalogMode_WithModeChildren_RejectsModeBeforeCheckingHost(bool hasScalar)
    {
        string failure = AssertFailsStartup("Federation:Backend:Mode:Kind", "should-not-be-echoed", $"{ModeKey} is invalid.", setup =>
        {
            setup.Unconfigure();
            if (hasScalar)
            {
                setup.Settings[ModeKey] = PrototypeCatalog;
            }
        });

        failure.ShouldNotContain("should-not-be-echoed");
    }

    [Fact]
    public void CatalogMode_FailureNamesTheSettingAndNeverEchoesAnInvalidValue()
    {
        const string Hostile = "Hostile-ModeValue-91";

        string text = AssertFailsStartup(ModeKey, Hostile, "Federation:Backend:Mode", setup => { });

        text.ShouldNotContain(Hostile);
    }

    [Fact]
    public void CatalogMode_WithoutTheHostSection_FailsStartupNamingIt()
    {
        string text = AssertFailsStartup(ModeKey, PrototypeCatalog, "Federation:Host", setup => setup.Unconfigure());

        text.ShouldContain("Federation:Backend:Mode");
    }

    [Fact]
    public void CatalogMode_WithAnInvalidHostSection_KeepsItsOwnValidation()
    {
        string text = AssertFailsStartup(ModeKey, PrototypeCatalog, "Federation:Host:Authority", setup => setup.Settings["Federation:Host:Authority"] = "http://not-https.example.test");

        text.ShouldNotContain("http://not-https.example.test");
    }

    [Fact]
    public async Task CatalogMode_WithoutASource_FailsStartupNamingTheSetting_EvenWithASeedRegistered()
    {
        var shards = new ScriptedShards();
        WebApplicationBuilder builder = CreateCatalogBuilder();
        builder.Services.AddSingleton(SearchWorld.Capabilities());
        builder.Services.AddSingleton<IShardClientFactory>(shards);
        await using WebApplication host = builder.Build();

        InvalidOperationException failure = await Should.ThrowAsync<InvalidOperationException>(
            host.StartAsync(TestContext.Current.CancellationToken));

        failure.Message.ShouldContain(ModeKey);
        failure.Message.ShouldContain(nameof(ICapabilityAdmissionSource));
        shards.Calls.Count.ShouldBe(0);
    }

    [Fact]
    public async Task CatalogMode_DoesNotMaskAFailureOfASuppliedSource()
    {
        WebApplicationBuilder builder = CreateCatalogBuilder();
        var sourceFailure = new InvalidOperationException("source-construction-defect");
        builder.Services.AddSingleton<ICapabilityAdmissionSource>(_ => throw sourceFailure);
        await using WebApplication host = builder.Build();

        InvalidOperationException failure = await Should.ThrowAsync<InvalidOperationException>(
            host.StartAsync(TestContext.Current.CancellationToken));

        failure.ShouldBeSameAs(sourceFailure);
    }

    [Theory]
    [InlineData("""{"Federation":{"Backend":{"Mode":null}}}""")]
    [InlineData("""{"Federation":{"Backend":{"Mode":["PrototypeCatalog"]}}}""")]
    public void Selection_ExplicitNullOrArray_IsInvalid(string json)
    {
        InvalidOperationException failure = Should.Throw<InvalidOperationException>(() => CatalogBackendSelection.IsSelected(Json(json)));

        failure.Message.ShouldContain(ModeKey);
    }

    private static string AssertFailsStartup(string key, string? value, string expectedPath, Action<SearchHostSetup> adjust)
    {
        var shards = new ScriptedShards();
        var source = new CapabilityPublicationWorkerTests.ScriptedAdmissions();
        Exception failure = Should.Throw<Exception>(() =>
        {
            using SearchHost host = SearchHost.Start(setup =>
            {
                setup.Shards = shards;
                setup.Settings[key] = value;
                setup.WaitForReadiness = false;
                setup.ConfigureServices = services => services.AddSingleton<ICapabilityAdmissionSource>(source);
                adjust(setup);
            });
        });

        string text = failure.ToString();
        text.ShouldContain(expectedPath);
        shards.Calls.Count.ShouldBe(0);
        source.Calls.ShouldBe(0);
        return text;
    }

    // Every node kind in FederationOptions against every JSON shape, read from a file on a cold configured host. The JSON
    // provider cannot tell null from {} (both arrive as a null value) nor "" from [] (both arrive as ""), so those pairs
    // share an outcome. FederationOptions has no dictionary. The in-memory shards are removed so only the file shapes them.
    // Columns: null, "", a non-empty scalar, {}, [], an object, an array. A = starts; R = fails naming the node's path.
    // An options object refuses "" (and []) only when nothing else gives it named settings, which is the case for every
    // object row here; the Federation section row shows the other case.
    private static readonly (string Kind, string Path, string Scalar, string Object, string Array, string Expected)[] Shapes =
    [
        ("number", "Limits:MaxPageSize", "50", """{ "A": 1 }""", "[ 50 ]", "RRARRRR"),
        ("caller limit", "Limits:Callers:RequestsPerMinute", "60", """{ "A": 1 }""", "[ 60 ]", "RRARRRR"),
        ("caller limits object", "Limits:Callers", "\"x\"", """{ "Burst": 4 }""", """[ { "Burst": 4 } ]""", "ARRARAR"),
        ("switch", "ProxyReads", "false", """{ "A": 1 }""", "[ false ]", "RRARRRR"),
        ("string", "Shards:0:Profile", "\"x\"", """{ "A": 1 }""", """[ "x" ]""", "AAAAARR"),
        ("options object", "Limits", "\"x\"", """{ "MaxPageSize": 50 }""", """[ { "MaxPageSize": 50 } ]""", "ARRARAR"),
        // Auth is also checked as written (#77): present, it must be an object of settings, so null and {} are refused too.
        ("nullable options object", "Shards:0:Auth", "\"x\"", """{ "Type": "None" }""", """[ { "Type": "None" } ]""", "RRRRRAR"),
        ("collection", "ChainResolution:Passthrough", Passthrough, $$"""{ "A": {{Passthrough}} }""", $"[ {Passthrough} ]", "AARAARA"),
        ("string element", "ChainResolution:Passthrough:0", Passthrough, """{ "A": 1 }""", $"[ {Passthrough} ]", "RRARRRR"),
        ("object element", "Shards:0", "\"x\"", """{ "Id": "a" }""", """[ { "Id": "a" } ]""", "RRRRRAR"),
        // The host's own settings are named children of the section, so "" (and []) beside them binds them, as it would
        // beside a command-line provider's empty parent value; a lone "" on an object is covered by the rows above.
        ("the Federation section", "", "\"x\"", """{ "ProxyReads": true }""", "[ { } ]", "AARAAAR"),
    ];

    private const string Passthrough = "\"Observation.subject:Patient\"";

    public static TheoryData<string, string, string, string, string?> ShapeMatrix()
    {
        string[] names = ["null", "\"\"", "scalar", "{}", "[]", "object", "array"];
        var data = new TheoryData<string, string, string, string, string?>();
        foreach ((string kind, string path, string scalar, string obj, string array, string expected) in Shapes)
        {
            string[] values = ["null", "\"\"", scalar, "{ }", "[ ]", obj, array];
            for (int i = 0; i < values.Length; i++)
            {
                string reported = path;
                string? failure = expected[i] == 'A' ? null : reported.Length == 0 ? "Federation" : "Federation:" + reported;
                data.Add(kind, names[i], path, Nest(path, values[i]), failure);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ShapeMatrix))]
    public async Task ConfiguredColdHost_EveryNodeKindAgainstEveryFileShape_StartsOrFailsNamingOnlyThePath(
        string kind, string shape, string path, string json, string? failure)
    {
        _ = (kind, shape, path);
        string file = WriteJson(json);
        try
        {
            await using WebApplication host = BuildColdHost(file, withoutShards: true);
            if (failure is null)
            {
                await host.StartAsync(TestContext.Current.CancellationToken);
                await host.StopAsync(TestContext.Current.CancellationToken);
                return;
            }

            Exception thrown = await Should.ThrowAsync<Exception>(host.StartAsync(TestContext.Current.CancellationToken));
            thrown.ToString().ShouldContain(failure + ": ");
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string Nest(string path, string value)
    {
        string json = value;
        foreach (string segment in path.Split(':', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            json = segment.All(char.IsAsciiDigit) ? $"[ {json} ]" : $$"""{ "{{segment}}": {{json}} }""";
        }

        return $$"""{ "Federation": {{json}} }""";
    }

    [Theory]
    [InlineData(new[] { "5", "Observation" }, "Federation:ChainResolution:Passthrough:5: must have the form")]
    [InlineData(new[] { "3", "Observation.subject:Patient", "7", "Observation.subject:Patient" }, "Federation:ChainResolution:Passthrough:7: repeats")]
    [InlineData(new[] { "10", "Observation.subject:Patient", "2", "bad" }, "Federation:ChainResolution:Passthrough:2: must have the form")]
    public async Task ConfiguredColdHost_WithSparseCollectionIndexes_ReportsTheConfiguredIndex(string[] entries, string expected)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var setup = new SearchHostSetup();
        for (int i = 0; i < entries.Length; i += 2)
        {
            setup.Settings[$"Federation:ChainResolution:Passthrough:{entries[i]}"] = entries[i + 1];
        }

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.AddPrimarySearch();
        await using WebApplication host = builder.Build();

        Exception failure = await Should.ThrowAsync<Exception>(host.StartAsync(TestContext.Current.CancellationToken));

        failure.ToString().ShouldContain(expected);
        failure.ToString().ShouldNotContain("Passthrough:0:");
        failure.ToString().ShouldNotContain("Passthrough:1:");
    }

    [Theory]
    [InlineData("Federation:Shards:5:Id", "z9z9", "Federation:Shards:5:", "Federation:Shards:2:")]
    [InlineData("Federation:Shards:0:LinkBaseAliases:4", "not a url", "Federation:Shards:0:LinkBaseAliases:4:", "Federation:Shards:0:LinkBaseAliases:0:")]
    public async Task SeededHost_WithASparseShardIndex_ReportsTheConfiguredIndex(string key, string value, string expected, string compacted)
    {
        var setup = new SearchHostSetup();
        setup.Settings[key] = value;
        WebApplicationBuilder builder = CreateSeededBuilder(setup, services => services.AddSingleton(setup.Capabilities!));
        await using WebApplication host = builder.Build();

        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.ToString().ShouldContain(expected);
        failure.ToString().ShouldNotContain(compacted);
        failure.ToString().ShouldNotContain(value);
    }

    // int.TryParse accepts a trailing NUL, so "5\u0000" once passed as an index and was later echoed in an item failure.
    [Theory]
    [InlineData("""{ "Federation": { "ChainResolution": { "Passthrough": { "5\u0000": "bad" } } } }""", "Federation:ChainResolution:Passthrough")]
    [InlineData("""{ "Federation": { "ChainResolution": { "Passthrough": { "\u00005": "bad" } } } }""", "Federation:ChainResolution:Passthrough")]
    [InlineData("""{ "Federation": { "ChainResolution": { "Passthrough": { " 5": "bad" } } } }""", "Federation:ChainResolution:Passthrough")]
    public async Task ConfiguredColdHost_WithANonDigitCollectionKeyFromAFile_ReportsOnlyTheCollection(string json, string expected)
    {
        string file = WriteJson(json);
        try
        {
            await using WebApplication host = BuildColdHost(file);

            Exception failure = await Should.ThrowAsync<Exception>(host.StartAsync(TestContext.Current.CancellationToken));

            string text = failure.ToString();
            text.ShouldContain(expected + ": is not a valid value.");
            System.Text.RegularExpressions.Regex.IsMatch(text, System.Text.RegularExpressions.Regex.Escape(expected) + ":[^ ]").ShouldBeFalse();
            text.ShouldNotContain("\0");
            text.ShouldNotContain("bad");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ConfiguredColdHost_WithANamedKeyUnderACollection_ReportsTheCollectionNotTheKey()
    {
        var setup = new SearchHostSetup();
        setup.Settings["Federation:ChainResolution:Passthrough:PrivateKeyName73"] = "Observation.subject:Patient";
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.AddPrimarySearch();
        await using WebApplication host = builder.Build();

        Exception failure = await Should.ThrowAsync<Exception>(host.StartAsync(TestContext.Current.CancellationToken));

        failure.ToString().ShouldContain("Federation:ChainResolution:Passthrough: is not a valid value.");
        failure.ToString().ShouldNotContain("PrivateKeyName73");
    }

    [Fact]
    public async Task ConfiguredColdHost_WithTheSettingOmittedFromAFile_StartsWithTheDefault()
    {
        string path = WriteJson("""{ "Federation": { "Limits": { "MaxChainKeys": 500 } } }""");
        try
        {
            await using WebApplication host = BuildColdHost(path);

            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SeededHost_WithAnInvalidFederationPolicy_FailsBeforeTheSeedFactoryRuns()
    {
        int seedCalls = 0;
        WebApplicationBuilder builder = CreateSeededBuilder(new SearchHostSetup { Capabilities = null }, services => services.AddSingleton<SearchCapabilities>(_ =>
        {
            Interlocked.Increment(ref seedCalls);
            throw new InvalidOperationException("The seed factory ran.");
        }));
        builder.Configuration["Federation:Limits:MaxPageSize"] = "0";
        await using WebApplication host = builder.Build();

        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            // In Program's order: the budget middleware resolves the search state before the host starts.
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.ToString().ShouldContain("Federation:Limits:MaxPageSize");
        failure.ToString().ShouldNotContain("The seed factory ran.");
        seedCalls.ShouldBe(0);
    }

    [Fact]
    public async Task SeededHost_ValidatesTheSamePolicyCopyItPublishes_EvenIfConfigurationChangesBeforeStart()
    {
        var setup = new SearchHostSetup();
        WebApplicationBuilder builder = CreateSeededBuilder(setup, services => services.AddSingleton(setup.Capabilities!));
        await using WebApplication host = builder.Build();
        host.UseRouting();
        host.UsePrimarySearchBudget();

        // A reload after the published search was built must not be what startup validates.
        host.Configuration["Federation:Limits:MaxPageSize"] = "0";

        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private static WebApplicationBuilder CreateSeededBuilder(SearchHostSetup setup, Action<IServiceCollection> seed)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        seed(builder.Services);
        builder.AddPrimarySearch();
        return builder;
    }

    private static WebApplication BuildColdHost(string jsonPath, bool withoutShards = false)
    {
        var setup = new SearchHostSetup();
        if (withoutShards)
        {
            // The shared test settings also carry generous caller limits; they would sit beside a file's Limits as named settings.
            foreach (string key in setup.Settings.Keys
                .Where(k => k.StartsWith("Federation:Shards:", StringComparison.Ordinal) || k.StartsWith("Federation:Limits:", StringComparison.Ordinal))
                .ToArray())
            {
                setup.Settings.Remove(key);
            }
        }

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        builder.Configuration.AddJsonFile(jsonPath, optional: false, reloadOnChange: false);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.AddPrimarySearch();
        return builder.Build();
    }

    private static string WriteJson(string json)
    {
        string path = Path.Combine(Path.GetTempPath(), $"federation-policy-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static void AssertNoValueEchoed(string text)
    {
        text.ShouldNotContain(HostilePassthrough);
        text.ShouldNotContain(HostileToken);
        text.ShouldNotContain(MalformedPrivate);
    }

    // Own StartAsync and disposal, as CreateCatalogBuilder does, so the startup failure is the one observed.
    private static async Task<string> AssertStartFailsAsync(
        bool catalog, string key, string value, CapabilityPublicationWorkerTests.ScriptedAdmissions source, ScriptedShards shards)
    {
        var setup = new SearchHostSetup();
        if (catalog)
        {
            setup.Settings[ModeKey] = PrototypeCatalog;
        }

        setup.Settings[key] = value;
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.AddPrimarySearch();
        builder.Services.AddSingleton<ICapabilityAdmissionSource>(source);
        builder.Services.AddSingleton<IShardClientFactory>(shards);
        await using WebApplication host = builder.Build();

        Exception failure = await Should.ThrowAsync<Exception>(host.StartAsync(TestContext.Current.CancellationToken));
        return failure.ToString();
    }

    // Own StartAsync and disposal separately so the startup exception is not racing Program.Run's host disposal.
    private static WebApplicationBuilder CreateCatalogBuilder()
    {
        var setup = new SearchHostSetup();
        setup.Settings[ModeKey] = PrototypeCatalog;
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        return builder.AddPrimarySearch();
    }

    private static async Task AssertColdAsync(SearchHost host)
    {
        int shardCalls = host.Shards.Calls.Count;
        (await host.GetAsync("/health/live", token: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync("/health/ready", token: null)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        SearchResult metadata = await host.GetAsync("/metadata", token: null);
        metadata.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        metadata.Body.ShouldBe(NotReady);
        SearchResult search = await host.GetAsync(Query);
        search.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        search.Body.ShouldBe(NotReady);
        host.Shards.Calls.Count.ShouldBe(shardCalls);
    }

    private static List<CapabilityPublicationWorker> Workers(SearchHost host) =>
        [.. host.Services.GetServices<IHostedService>().OfType<CapabilityPublicationWorker>()];

    private static IConfiguration Json(string json) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
}
