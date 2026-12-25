using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.UnitTests.Http;
using Microsoft.Extensions.DependencyInjection;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// The vNext A1 "features disabled" release check over the real HTTPS transport: with a distinct write credential
/// configured on every owner, the v1 search, authorization, paging and proxied-read paths never acquire a write
/// identity, and the owners only ever see tokens the federation's own credential provider issued, never the caller's.
/// With writes enabled the same holds, and admitted writes reach no owner.
/// </summary>
/// <remarks>
/// Every <see cref="CatalogBackendRig"/> test is part of this check as well: the rig configures the write credentials and
/// fails its disposal if a write identity was acquired or a caller token reached an owner (see
/// <see cref="CatalogBackendRig.AssertNoWriteIdentityOrForwarding"/>). This class drives the corpus explicitly in both
/// switch positions and asserts the same facts inline, so a failure names the request.
/// </remarks>
public sealed class WritesDisabledReleaseCheckTests
{
    private const string Search = "/Patient?name=Orchid&_count=1";
    private const string SearchTarget = "/fhir/Patient?name=Orchid&_count=1";

    // East holds Patient/p1 in the owners' default script.
    private const string Read = "/shards/k7q2/Patient/p1";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheV1Corpus_NeverAcquiresAWriteIdentity_AndNeverForwardsTheCallerToken(bool writesEnabled)
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => request.Target != SearchTarget
            ? null
            : ScriptedResponse.Json(Searchsets.Page(
                server.BaseUrl + request.Target["/fhir".Length..], null, null, Searchsets.Entry(Searchsets.Patient("dup"))));
        using SearchHost host = await rig.StartAdmittedAsync(writesEnabled: writesEnabled);
        string caller = host.Token();
        string writer = QualifiedWriteTests.Writer(host);

        // Structural: the read transport is built over a registry that holds no write identity at all.
        host.Services.GetRequiredService<ShardRegistry>().Shards.ShouldAllBe(shard => shard.WriteAuth == null);

        // Search, then every next page.
        SearchResult page = await host.GetAsync(Search, caller);
        page.StatusCode.ShouldBe(HttpStatusCode.OK);
        int pages = 1;
        while (page.Link("next") is { } next)
        {
            await WriteAsync(host, writesEnabled, writer);
            page = await host.GetAsync(SearchHost.ToLocal(next), caller);
            page.StatusCode.ShouldBe(HttpStatusCode.OK);
            pages++;
        }

        pages.ShouldBeGreaterThan(1, "the corpus pages");

        // The proxied read, and the authorization refusals of both.
        (await host.GetAsync(Read, caller)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync(Search, token: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await host.GetAsync(Read, token: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await host.GetAsync(Search, writer)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await host.GetAsync(Read, writer)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await WriteAsync(host, writesEnabled, writer);

        rig.Credentials.Requested.ShouldNotBeEmpty("the corpus reached the owners");
        rig.Credentials.Requested.ShouldAllBe(auth => !rig.WriteIdentities.Contains(auth), "reads use only the read identity");
        foreach (RecordedRequest request in rig.Owners.East.Requests.Concat(rig.Owners.West.Requests))
        {
            request.HeaderValues("Authorization").ShouldBe(
                [.. request.HeaderValues("Authorization").Where(v => rig.Credentials.Issued.Contains(v["Bearer ".Length..]))],
                $"{request.Method} {request.Target} carries only a token the federation's provider issued");
            request.HeaderValues("Authorization").ShouldNotContain($"Bearer {caller}");
            request.HeaderValues("Authorization").ShouldNotContain($"Bearer {writer}");
            (request.Method == "GET" || (request.Method == "POST" && request.Target.Contains("/_search", StringComparison.Ordinal)))
                .ShouldBeTrue($"{request.Method} {request.Target} is a read");
        }
    }

    /// <summary>
    /// With writes disabled, stale or invalid write settings on a catalog host change nothing: the view is admitted from the
    /// owners, search pages, and the registry the read transport and the view are built on has the version of the write-free
    /// configuration.
    /// </summary>
    [Fact]
    public async Task WithWritesDisabled_StaleWriteSettings_LeaveAdmissionAndTheRegistryVersionUnchanged()
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => request.Target != SearchTarget
            ? null
            : ScriptedResponse.Json(Searchsets.Page(
                server.BaseUrl + request.Target["/fhir".Length..], null, null, Searchsets.Entry(Searchsets.Patient("dup"))));
        using SearchHost host = await rig.StartAdmittedAsync(configure: setup =>
        {
            setup.Settings["Federation:Shards:0:WriteAuth:Type"] = "Bogus";
            setup.Settings["Federation:Shards:1:WriteAuth:ClientId"] = string.Empty;
            setup.Settings[$"Federation:Host:WriteRoles:{SearchWorld.ReaderRole}:0"] = "Patient";
        });

        (await host.GetAsync(Search, host.Token())).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await host.GetAsync(Read, host.Token())).StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Services.GetRequiredService<ShardRegistry>().Version.ShouldBe(rig.Registry.Version);
    }

    /// <summary>
    /// A switch that is a section rather than a boolean scalar is refused at startup, not read as off. Only a file-based
    /// configuration can express it (the test host's setting channel also passes every parent path with an empty value), so
    /// this uses the rig, whose host reads its <c>Federation</c> settings from <c>appsettings.json</c>.
    /// </summary>
    [Theory]
    [InlineData("Federation:Writes:Enabled:0")]
    [InlineData("Federation:Writes:Enabled:Value")]
    public async Task ASwitchWithChildren_FailsStartup(string key)
    {
        await using var rig = new CatalogBackendRig();

        OptionsValidationException failure = (await rig.StartFailureAsync(setup => setup.Settings[key] = "true")).ShouldBeOfType<OptionsValidationException>();

        failure.Message.ShouldContain("Federation:Writes:Enabled");
    }

    public static TheoryData<string, string> MalformedWriteAuth => new()
    {
        { "a scalar", "\"typo\"" },
        { "an empty string", "\"\"" },
        { "an explicit null", "null" },
        { "an empty object", "{}" },
        { "an object without Type", """{"Resource":"https://fhir.example","ClientId":"writer"}""" },
    };

    /// <summary>
    /// With writes enabled, a <c>WriteAuth</c> that is present must be a complete object. Binding would silently drop a scalar,
    /// a null or an empty object and leave the shard without a write credential, so the raw shape is checked first, on a cold
    /// host started from a real settings file.
    /// </summary>
    [Theory]
    [MemberData(nameof(MalformedWriteAuth))]
    public async Task ColdStartupWithWritesEnabled_RefusesAMalformedWriteAuthInTheSettingsFile(string because, string json)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root => Shard(root, 0)["WriteAuth"] = JsonNode.Parse(json);

        OptionsValidationException failure = (await rig.StartFailureAsync(setup => setup.Settings["Federation:Writes:Enabled"] = "true")).ShouldBeOfType<OptionsValidationException>(because);

        failure.Message.ShouldContain("Federation:Shards:0:WriteAuth", Case.Sensitive, because);
    }

    public static TheoryData<string, string> MalformedWriteAuthField => new()
    {
        { "an object", """{"Value":"writer"}""" },
        { "an empty object", "{}" },
        { "an array", """["writer"]""" },
        { "an empty array, which the JSON provider reads as an empty value", "[]" },
        { "an explicit null", "null" },
        { "an empty string", "\"\"" },
        { "whitespace", "\"  \"" },
    };

    /// <summary>
    /// Binding drops a field that is not a usable single value, and a dropped or blank <c>ClientId</c> silently makes a managed
    /// identity the host's system-assigned one. With writes enabled, every supplied <c>WriteAuth</c> field must therefore be a
    /// non-blank scalar; only omitting a field means absent.
    /// </summary>
    [Theory]
    [MemberData(nameof(MalformedWriteAuthField))]
    public async Task ColdStartupWithWritesEnabled_RefusesAWriteAuthFieldThatIsNotASingleValue(string because, string json)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root => ((JsonObject)Shard(root, 0)["WriteAuth"]!)["ClientId"] = JsonNode.Parse(json);

        OptionsValidationException failure = (await rig.StartFailureAsync(setup => setup.Settings["Federation:Writes:Enabled"] = "true")).ShouldBeOfType<OptionsValidationException>(because);

        failure.Message.ShouldContain("Federation:Shards:0:WriteAuth:ClientId", Case.Sensitive, because);
    }

    public static TheoryData<string, string, string> MalformedWriteAuthFieldShapes => new()
    {
        { "an object ClientId", "ClientId", """{"Value":"writer"}""" },
        { "an array ClientId", "ClientId", """["writer"]""" },
        { "a null ClientId", "ClientId", "null" },
        { "an object Type", "Type", """{"Value":"ManagedIdentity"}""" },
        { "an array Resource", "Resource", """["https://fhir.example","https://other.example"]""" },
        { "a nested object TenantId", "TenantId", """{"a":{"b":"c"}}""" },
    };

    /// <summary>
    /// Writes off is v1: no <c>WriteAuth</c> shape, however malformed its fields, may reach the binder that builds the read
    /// view. The catalog host admits from the owners, becomes ready and searches, and its registry has the version of the
    /// configuration with no <c>WriteAuth</c> at all (readiness itself proves the view's configured registry matched it).
    /// </summary>
    [Theory]
    [MemberData(nameof(MalformedWriteAuthFieldShapes))]
    public async Task WithWritesDisabled_AnyWriteAuthFieldShapeInTheSettingsFile_LeavesTheReadPathReady(string because, string field, string json)
    {
        await using var rig = new CatalogBackendRig();
        rig.Owners.Override = (server, request) => request.Target != SearchTarget
            ? null
            : ScriptedResponse.Json(Searchsets.Page(
                server.BaseUrl + request.Target["/fhir".Length..], null, null, Searchsets.Entry(Searchsets.Patient("dup"))));
        rig.EditSettingsFile = root =>
        {
            for (int shard = 0; shard < 2; shard++)
            {
                ((JsonObject)Shard(root, shard)["WriteAuth"]!)[field] = JsonNode.Parse(json);
            }
        };

        using SearchHost host = await rig.StartAdmittedAsync();

        (await host.GetAsync(Search, host.Token())).StatusCode.ShouldBe(HttpStatusCode.OK, because);
        (await host.GetAsync(Read, host.Token())).StatusCode.ShouldBe(HttpStatusCode.OK, because);
        host.Services.GetRequiredService<ShardRegistry>().Version.ShouldBe(rig.Registry.Version, because);
    }

    [Theory]
    [InlineData("\"typo\"")]
    [InlineData("\"\"")]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task ColdStartupWithWritesDisabled_IgnoresAMalformedWriteAuthInTheSettingsFile(string json)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root => Shard(root, 0)["WriteAuth"] = JsonNode.Parse(json);

        using SearchHost host = rig.Start();
        await host.WaitForReadinessAsync();
    }

    public static TheoryData<string, string, bool> PresentButEmptySwitch => new()
    {
        { "an explicit null", "null", true },
        { "an empty object", "{}", true },
        { "an explicit null", "null", false },
        { "an empty object", "{}", false },
    };

    /// <summary>
    /// Only omitting <c>Federation:Writes:Enabled</c> means off. A JSON <see langword="null"/> or empty object has no value
    /// and no children, but it is present, and is refused whether or not the host is a configured read host.
    /// </summary>
    [Theory]
    [MemberData(nameof(PresentButEmptySwitch))]
    public async Task ASwitchThatIsPresentButEmptyInTheSettingsFile_FailsStartup(string because, string json, bool readHost)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root =>
        {
            if (!readHost)
            {
                Unconfigure(root);
            }

            root["Federation"]!["Writes"] = new JsonObject { ["Enabled"] = JsonNode.Parse(json) };
        };

        Exception failure = await StartupFailureAsync(rig, readHost, null, $"{because}, read host: {readHost}");

        failure.Message.ShouldContain("Federation:Writes:Enabled", Case.Sensitive);
    }

    public static TheoryData<string, bool> NulPaddedSwitch => new()
    {
        { "true\u0000", true },
        { "\u0000true", true },
        { "false\u0000", true },
        { "true\u0000", false },
        { "\u0000true", false },
    };

    /// <summary>
    /// Only whitespace around the value is ignored. <see cref="bool.TryParse(string, out bool)"/> also strips NUL characters,
    /// so a NUL-padded value would enable admission; it is refused, with or without a configured read host.
    /// </summary>
    [Theory]
    [MemberData(nameof(NulPaddedSwitch))]
    public async Task ANulPaddedSwitchInTheSettingsFile_FailsStartup(string value, bool readHost)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root =>
        {
            if (!readHost)
            {
                Unconfigure(root);
            }

            root["Federation"]!["Writes"] = new JsonObject { ["Enabled"] = value };
        };

        Exception failure = await StartupFailureAsync(rig, readHost, null, $"{Uri.EscapeDataString(value)}, read host: {readHost}");

        // The switch's own refusal, not the later "writes need a host" one a value read as true would reach.
        failure.Message.ShouldBe("Federation:Writes:Enabled must be true or false.");
    }

    [Fact]
    public async Task AWhitespacePaddedSwitchInTheSettingsFile_IsAccepted()
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root => root["Federation"]!["Writes"] = new JsonObject { ["Enabled"] = " \tTRUE\r\n" };

        using SearchHost host = await rig.StartAdmittedAsync();

        (await host.Client.GetAsync(new Uri("/shards/k7q2/Patient/p1", UriKind.Relative), TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "enabled or not, the read route needs a token");
        host.Services.GetRequiredService<Api.Search.FederationPolicy>().Writes.Enabled.ShouldBeTrue();
    }

    /// <summary>
    /// A write-credential error names the shard by its configured index, even when the indexes are sparse: the second shard,
    /// configured at <c>Shards:5</c>, is reported as 5, not as its list position 1.
    /// </summary>
    [Theory]
    [InlineData("pair")]
    [InlineData("shape")]
    public async Task AWriteCredentialError_NamesASparseShardByItsConfiguredIndex(string problem)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root =>
        {
            var shards = (JsonObject)root["Federation"]!["Shards"]!;
            JsonNode second = shards["1"]!;
            shards.Remove("1");
            shards["5"] = second;
            var writeAuth = (JsonObject)second["WriteAuth"]!;
            if (problem == "pair")
            {
                writeAuth.Remove("ClientId"); // the read identity is the host's system-assigned one as well
            }
            else
            {
                writeAuth["ClientId"] = new JsonObject();
            }
        };

        OptionsValidationException failure = (await rig.StartFailureAsync(setup => setup.Settings["Federation:Writes:Enabled"] = "true")).ShouldBeOfType<OptionsValidationException>();

        failure.Message.ShouldContain(problem == "pair"
            ? "Federation:Shards:5:WriteAuth: must name a different principal from Auth."
            : "Federation:Shards:5:WriteAuth:ClientId: must be a single non-blank value", Case.Sensitive);
        failure.Message.ShouldNotContain("Federation:Shards:1:", Case.Sensitive);
    }

    /// <summary>
    /// A shard key that is not a decimal index is refused under the catalog's diagnostic contract, which never echoes the
    /// provider-supplied key: it could carry anything, including line breaks that forge further diagnostics.
    /// </summary>
    [Theory]
    [InlineData("east", "Federation:Shards: every entry key must be a non-negative decimal index.")]
    [InlineData("1\r\nFederation:Shards:0:WriteAuth: forged", "Federation:Shards: every entry key must be a non-negative decimal index.")]
    [InlineData("-1", "Federation:Shards: every entry key must be a non-negative decimal index.")]
    [InlineData("00", "Federation:Shards: must not repeat an index.")]
    [InlineData("1\u0000", "Federation:Shards: every entry key must be a non-negative decimal index.")]
    [InlineData("\u00001", "Federation:Shards: every entry key must be a non-negative decimal index.")]
    public async Task AShardKeyThatIsNotADecimalIndex_IsRefusedWithoutBeingEchoed(string key, string expected)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root =>
        {
            var shards = (JsonObject)root["Federation"]!["Shards"]!;
            JsonNode second = shards["1"]!;
            shards.Remove("1");
            shards[key] = second;
            second["WriteAuth"] = "typo";
        };

        OptionsValidationException failure = (await rig.StartFailureAsync(setup => setup.Settings["Federation:Writes:Enabled"] = "true")).ShouldBeOfType<OptionsValidationException>();

        failure.Message.ShouldContain(expected, Case.Sensitive);
        if (key != "00")
        {
            failure.Message.ShouldNotContain(key, Case.Sensitive);
        }

        failure.Message.ShouldNotContain("forged", Case.Sensitive);
    }

    public static TheoryData<string, string?> MalformedWriteRoles => new()
    {
        { "a scalar", "\"Patient\"" },
        { "an empty array", "[]" },
        { "an explicit null", "null" },
        { "an empty object", "{}" },
        { "absent", null },
        { "an array of types instead of an object of roles", """["Patient"]""" },
        { "an array of type arrays, which would grant a role named 0", """[["Patient"]]""" },
        { "a role named with digits only", """{"0":["Patient"]}""" },
        { "a role named with a zero-padded number", """{"007":["Patient"]}""" },
        { "a role whose types are an object, not an array", """{"Federation.Writer":{"first":"Patient"}}""" },
        { "a role whose types are a scalar", """{"Federation.Writer":"Patient"}""" },
        { "a role whose types are empty", """{"Federation.Writer":[]}""" },
    };

    /// <summary>
    /// With writes enabled, <c>Federation:Host:WriteRoles</c> must grant at least one role: an object of role names, each
    /// an array of resource types. Anything else, including absence, null, an empty array or object and a scalar, would
    /// leave no writer able to write (every write 403) while the host reports itself healthy, so it fails startup with a
    /// path-only error that echoes no value.
    /// </summary>
    [Theory]
    [MemberData(nameof(MalformedWriteRoles))]
    public async Task WithWritesEnabled_AWriteRolesThatGrantsNothingInTheSettingsFile_FailsStartup(string because, string? json)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root =>
        {
            var host = (JsonObject)root["Federation"]!["Host"]!;
            host.Remove("WriteRoles");
            if (json is not null)
            {
                host["WriteRoles"] = JsonNode.Parse(json);
            }
        };

        OptionsValidationException failure = (await rig.StartFailureAsync(setup => setup.Settings["Federation:Writes:Enabled"] = "true")).ShouldBeOfType<OptionsValidationException>(because);

        failure.Message.ShouldBe("Federation:Host:WriteRoles is missing or invalid.", because);
    }

    [Fact]
    public async Task WithWritesDisabled_AScalarWriteRolesInTheSettingsFile_IsIgnored()
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root => root["Federation"]!["Host"]!["WriteRoles"] = "Patient";

        using SearchHost host = await rig.StartAdmittedAsync();

        host.Services.GetRequiredService<Api.Search.FederationPolicy>().Writes.RoleGrants.ShouldBeEmpty();
    }

    public static TheoryData<string, string?, bool> HostShapes => new()
    {
        { "an empty string", "\"\"", true },
        { "an empty array, which the JSON provider reads as an empty string", "[]", true },
        { "an explicit null", "null", false },
        { "an empty object", "{}", false },
        { "absent", null, false },
    };

    /// <summary>
    /// Writes off is v1. In v1 (main at be49369) a <c>Federation:Host</c> section configures a read host exactly when
    /// <c>GetSection("Federation:Host").Exists()</c>: an empty string or array is present and fails startup on its missing
    /// <c>PublicBaseUrl</c>, while a null, an empty object or an absent section leaves search unconfigured. Each shape is
    /// checked against that v1 predicate applied to the very file the host reads.
    /// </summary>
    [Theory]
    [MemberData(nameof(HostShapes))]
    public async Task WithWritesDisabled_EveryHostSectionShape_BehavesAsInV1(string because, string? json, bool v1ReadHost)
    {
        await using var rig = new CatalogBackendRig();
        string? file = null;
        rig.EditSettingsFile = root =>
        {
            Unconfigure(root);
            if (json is not null)
            {
                root["Federation"]!["Host"] = JsonNode.Parse(json);
            }

            file = new JsonObject { ["Federation"] = root["Federation"]!.DeepClone() }.ToJsonString();
        };

        if (v1ReadHost)
        {
            Should.Throw<InvalidOperationException>(
                () =>
                {
                    using SearchHost host = rig.Start();
                },
                because).Message.ShouldBe("Federation:Host:PublicBaseUrl is missing or invalid.", because);
        }
        else
        {
            using SearchHost host = rig.Start();
            host.Services.GetService<Api.Search.SearchHostSettings>().ShouldBeNull(because);
        }

        V1IsReadHost(file.ShouldNotBeNull()).ShouldBe(v1ReadHost, $"{because}: the v1 predicate on the same file");
    }

    /// <summary>
    /// With writes on, every shape that is not a read host fails startup: an empty string or array as in v1 (its
    /// <c>PublicBaseUrl</c> is missing), and a null, empty or absent section because writes need a read host.
    /// </summary>
    [Theory]
    [MemberData(nameof(HostShapes))]
    public async Task WithWritesEnabled_EveryHostSectionShapeWithoutReadSettings_FailsStartup(string because, string? json, bool v1ReadHost)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root =>
        {
            Unconfigure(root);
            if (json is not null)
            {
                root["Federation"]!["Host"] = JsonNode.Parse(json);
            }

            root["Federation"]!["Writes"] = new JsonObject { ["Enabled"] = "true" };
        };

        Should.Throw<InvalidOperationException>(
            () =>
            {
                using SearchHost host = rig.Start();
            },
            because).Message.ShouldBe(
                v1ReadHost
                    ? "Federation:Host:PublicBaseUrl is missing or invalid."
                    : "Federation:Writes:Enabled requires a valid Federation:Host section.",
                because);
    }

    /// <summary>
    /// The one intended difference from v1: a <c>Federation:Host</c> holding only <c>WriteRoles</c> is not a read host. In v1
    /// it was present, so it failed startup.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostSectionHoldingOnlyWriteRoles_IsNotAReadHost(bool writesEnabled)
    {
        await using var rig = new CatalogBackendRig();
        string? file = null;
        rig.EditSettingsFile = root =>
        {
            Unconfigure(root);
            root["Federation"]!["Host"] = JsonNode.Parse("""{"WriteRoles":{"Federation.Writer":["Patient"]}}""");
            if (writesEnabled)
            {
                root["Federation"]!["Writes"] = new JsonObject { ["Enabled"] = "true" };
            }

            file = new JsonObject { ["Federation"] = root["Federation"]!.DeepClone() }.ToJsonString();
        };

        if (writesEnabled)
        {
            Should.Throw<InvalidOperationException>(() =>
            {
                using SearchHost host = rig.Start();
            }).Message.ShouldBe("Federation:Writes:Enabled requires a valid Federation:Host section.");
        }
        else
        {
            using SearchHost host = rig.Start();
            host.Services.GetService<Api.Search.SearchHostSettings>().ShouldBeNull();
        }

        V1IsReadHost(file.ShouldNotBeNull()).ShouldBeTrue("v1 differs here, deliberately");
    }

    public static TheoryData<string, string> WritesSectionShapes => new()
    {
        { "an empty string", "\"\"" },
        { "an empty array", "[]" },
        { "an explicit null", "null" },
        { "an empty object", "{}" },
        { "an object without Enabled", """{"Other":"x"}""" },
    };

    /// <summary>
    /// v1 had no <c>Federation:Writes</c> and ignored it. With <c>Enabled</c> omitted, any shape of the section leaves
    /// writes off and the read host admits and searches as before.
    /// </summary>
    [Theory]
    [MemberData(nameof(WritesSectionShapes))]
    public async Task AWritesSectionWithoutEnabled_LeavesTheV1HostUnchanged(string because, string json)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root => root["Federation"]!["Writes"] = JsonNode.Parse(json);

        using SearchHost host = await rig.StartAdmittedAsync();

        host.Services.GetRequiredService<Api.Search.FederationPolicy>().Writes.Enabled.ShouldBeFalse(because);
        (await host.GetAsync(Read, host.Token())).StatusCode.ShouldBe(HttpStatusCode.OK, because);
    }

    // The v1 rule (main at be49369): search is configured when the Federation:Host section exists.
    private static bool V1IsReadHost(string file) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(file))).Build()
            .GetSection("Federation:Host").Exists();

    /// <summary>The controls: with <c>Enabled</c> omitted, both file-backed hosts start.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASwitchOmittedFromTheSettingsFile_IsOff(bool readHost)
    {
        await using var rig = new CatalogBackendRig();
        rig.EditSettingsFile = root =>
        {
            if (!readHost)
            {
                Unconfigure(root);
            }

            root["Federation"]!["Writes"] = new JsonObject();
        };

        using SearchHost host = rig.Start();
        using HttpResponseMessage live = await host.Client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);
        live.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static JsonObject Shard(JsonObject root, int index) => (JsonObject)root["Federation"]!["Shards"]![index.ToString(System.Globalization.CultureInfo.InvariantCulture)]!;

    // Leaves a host with no Federation:Host, no backend and no shards: not a read host.
    private static void Unconfigure(JsonObject root)
    {
        var federation = (JsonObject)root["Federation"]!;
        federation.Remove("Host");
        federation.Remove("Backend");
        federation.Remove("Shards");
    }

    /// <summary>Sends one admitted write of each kind; enabled, each is refused before dispatch, disabled each is the v1 405.</summary>
    private static async Task WriteAsync(SearchHost host, bool writesEnabled, string writer)
    {
        foreach ((string method, string path, string? body) in new[]
        {
            ("POST", "/shards/k7q2/Patient", """{"resourceType":"Patient"}"""),
            ("PUT", "/shards/k7q2/Patient/dup", """{"resourceType":"Patient","id":"dup"}"""),
            ("DELETE", "/shards/k7q2/Patient/dup", (string?)null),
        })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.TryAddWithoutValidation("Idempotency-Key", "\"release-check\"");
            if (body is not null)
            {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/fhir+json");
            }

            SearchResult result = await host.SendAsync(request, writer);
            result.StatusCode.ShouldBe(writesEnabled ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.MethodNotAllowed, $"{method} {path}");
        }
    }

    // A host with a read host reports a startup failure through the Federation policy check (OptionsValidationException);
    // a host without one registers no policy, so the write switch fails while the host is built.
    private static async Task<Exception> StartupFailureAsync(
        CatalogBackendRig rig, bool readHost, Action<SearchHostSetup>? configure, string? because = null)
    {
        Exception failure = await rig.StartFailureAsync(configure);
        return readHost ? failure.ShouldBeOfType<OptionsValidationException>(because) : failure.ShouldBeOfType<InvalidOperationException>(because);
    }
}
