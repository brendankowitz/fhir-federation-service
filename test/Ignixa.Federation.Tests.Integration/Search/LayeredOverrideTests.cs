using System.Text;
using System.Text.Json.Nodes;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Tests.Integration.Writes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// With layered configuration, a higher-priority source that sets a grant or credential section itself (<c>null</c>,
/// <c>""</c> or <c>[]</c>) overrides it; the merged view would still show a lower-priority source's children under it, and
/// reading that would keep the grants or credential the override meant to replace. For <c>Roles</c>, <c>WriteRoles</c>,
/// <c>Auth</c> and <c>WriteAuth</c> the override wins, so the section is the override's value, which fails startup with the
/// section's path-only message. An override that supplies children of its own still merges as before.
/// </summary>
public sealed class LayeredOverrideTests
{
    private const string RolesInvalid = "Federation:Host:Roles is missing or invalid.";
    private const string WriteRolesInvalid = "Federation:Host:WriteRoles is missing or invalid.";

    public static TheoryData<string> Overrides => ["null", "\"\"", "[]"];

    [Theory]
    [MemberData(nameof(Overrides))]
    public async Task ARolesOverride_FailsStartup(string value)
    {
        Exception failure = await StartFailureAsync(Override("Host", new JsonObject { ["Roles"] = JsonNode.Parse(value) }), writes: false);

        failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("Federation:Host:Roles is missing or invalid.");
    }

    [Theory]
    [MemberData(nameof(Overrides))]
    public async Task AWriteRolesOverride_WithWritesOn_FailsStartup(string value)
    {
        Exception failure = await StartFailureAsync(Override("Host", new JsonObject { ["WriteRoles"] = JsonNode.Parse(value) }), writes: true);

        failure.Message.ShouldBe("Federation:Host:WriteRoles is missing or invalid.");
    }

    [Theory]
    [MemberData(nameof(Overrides))]
    public async Task AnAuthOverride_FailsStartup(string value)
    {
        Exception failure = await StartFailureAsync(Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = JsonNode.Parse(value) } }), writes: false);

        failure.Message.ShouldBe("Federation:Shards:0:Auth: must be an object holding the credential's settings.");
    }

    [Theory]
    [MemberData(nameof(Overrides))]
    public async Task AWriteAuthOverride_WithWritesOn_FailsStartup(string value)
    {
        Exception failure = await StartFailureAsync(Override("Shards", new JsonObject { ["0"] = new JsonObject { ["WriteAuth"] = JsonNode.Parse(value) } }), writes: true);

        failure.Message.ShouldBe("Federation:Shards:0:WriteAuth: must be an object holding the write credential's settings.");
    }

    /// <summary>In catalog mode the override is refused before the transport sends anything or acquires a credential.</summary>
    [Fact]
    public async Task AnAuthOverride_FailsACatalogStart_BeforeAnyOwnerCall()
    {
        await using var rig = new CatalogBackendRig();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""{"Federation":{"Shards":{"0":{"Auth":null}}}}"""));

        Exception? failure = await rig.TryStartAsync(overlay: new JsonStreamConfigurationSource { Stream = stream });

        failure.ShouldNotBeNull().Message.ShouldBe("Federation:Shards:0:Auth: must be an object holding the credential's settings.");
        rig.Owners.East.Requests.ShouldBeEmpty();
        rig.Owners.West.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
    }

    /// <summary>An override with children of its own merges with the base, as before, and starts.</summary>
    [Fact]
    public async Task OverridesWithChildren_StillMerge_AndStart()
    {
        JsonObject root = Override("Host", new JsonObject
        {
            ["Roles"] = new JsonObject { ["Other.Reader"] = new JsonArray("Patient") },
            ["WriteRoles"] = new JsonObject { ["Other.Writer"] = new JsonArray("Patient") },
        });
        ((JsonObject)root["Federation"]!)["Shards"] = new JsonObject
        {
            ["0"] = new JsonObject
            {
                ["Auth"] = new JsonObject { ["Resource"] = "https://fhir.example" },
                ["WriteAuth"] = new JsonObject { ["ClientId"] = "federation-writer" },
            },
        };

        await using WebApplication host = Build(root, writes: true);
        host.UseRouting();
        host.UsePrimarySearchBudget();
        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Services.GetRequiredService<SearchHostSettings>().RoleGrants.Keys.ShouldContain("Federation.Reader");
        host.Services.GetRequiredService<SearchHostSettings>().RoleGrants.Keys.ShouldContain("Other.Reader");
        host.Services.GetRequiredService<FederationPolicy>().Writes.RoleGrants.Keys.ShouldBe([QualifiedWriteTests.WriterRole, "Other.Writer"], ignoreOrder: true);
    }

    /// <summary>
    /// The cutoff applies at every node under a grant or credential section, not only the section: a higher-priority
    /// <c>null</c>, <c>""</c> or <c>[]</c> at a role, a type entry or a credential field never leaves the lower source's
    /// children of that node in force. Each fails startup with the section's path-only message.
    /// </summary>
    [Theory]
    [InlineData("Roles", "section")]
    [InlineData("Roles", "role")]
    [InlineData("Roles", "entry")]
    [InlineData("WriteRoles", "section")]
    [InlineData("WriteRoles", "role")]
    [InlineData("WriteRoles", "entry")]
    [InlineData("Auth", "section")]
    [InlineData("Auth", "field")]
    [InlineData("WriteAuth", "section")]
    [InlineData("WriteAuth", "field")]
    public async Task AnOverrideAtAnyDepth_FailsStartup(string section, string depth)
    {
        ArgumentNullException.ThrowIfNull(section);
        foreach (string clear in new[] { "null", "\"\"", "[]" })
        {
            JsonNode? value = JsonNode.Parse(clear);
            (JsonObject overrideRoot, string expected) = (section, depth) switch
            {
                ("Roles", "section") => (Override("Host", new JsonObject { ["Roles"] = value }), RolesInvalid),
                ("Roles", "role") => (Override("Host", new JsonObject { ["Roles"] = new JsonObject { ["Federation.Reader"] = value } }), RolesInvalid),
                ("Roles", _) => (Override("Host", new JsonObject { ["Roles"] = new JsonObject { ["Federation.Reader"] = new JsonObject { ["0"] = value } } }), RolesInvalid),
                ("WriteRoles", "section") => (Override("Host", new JsonObject { ["WriteRoles"] = value }), WriteRolesInvalid),
                ("WriteRoles", "role") => (Override("Host", new JsonObject { ["WriteRoles"] = new JsonObject { [QualifiedWriteTests.WriterRole] = value } }), WriteRolesInvalid),
                ("WriteRoles", _) => (Override("Host", new JsonObject { ["WriteRoles"] = new JsonObject { [QualifiedWriteTests.WriterRole] = new JsonObject { ["0"] = value } } }), WriteRolesInvalid),
                ("Auth", "section") => (Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = value } }), "Federation:Shards:0:Auth: must be an object holding the credential's settings."),
                ("Auth", _) => (Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = new JsonObject { ["Resource"] = value } } }), "Federation:Shards:0:Auth:Resource: must be a single non-blank value; omit it to leave it unset."),
                ("WriteAuth", "section") => (Override("Shards", new JsonObject { ["0"] = new JsonObject { ["WriteAuth"] = value } }), "Federation:Shards:0:WriteAuth: must be an object holding the write credential's settings."),
                _ => (Override("Shards", new JsonObject { ["0"] = new JsonObject { ["WriteAuth"] = new JsonObject { ["ClientId"] = value } } }), "Federation:Shards:0:WriteAuth:ClientId: must be a single non-blank value; omit it to leave it unset."),
            };

            Exception failure = await StartFailureAsync(overrideRoot, writes: section.StartsWith("Write", StringComparison.Ordinal));

            failure.Message.ShouldBe(expected, $"{section} cleared at the {depth} with {clear}");
        }
    }

    /// <summary>A clear of a role in a middle source is not revived by a source above it that supplies the role again.</summary>
    [Theory]
    [InlineData("Roles", "Federation.Reader")]
    [InlineData("WriteRoles", QualifiedWriteTests.WriterRole)]
    public async Task ARoleClearedInAMiddleSource_IsNotRevivedByASourceAboveIt(string grants, string role)
    {
        JsonObject middle = Override("Host", new JsonObject { [grants] = new JsonObject { [role] = null } });
        KeyValuePair<string, string?>[] top = [Pair($"Federation:Host:{grants}:{role}", ""), Pair($"Federation:Host:{grants}:{role}:1", "Observation")];

        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            await using WebApplication host = Build(middle, writes: grants == "WriteRoles", top);
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.Message.ShouldBe(grants == "Roles" ? RolesInvalid : WriteRolesInvalid);
    }

    /// <summary>
    /// The highest source that clears a section is a cutoff. A source above it may report the section with an empty value
    /// and children of its own, which would merge, but the merged view would also revive the children of the source below
    /// the clear, so the section is refused with its message.
    /// </summary>
    [Theory]
    [InlineData("Roles", "null")]
    [InlineData("Roles", "\"\"")]
    [InlineData("Roles", "[]")]
    [InlineData("WriteRoles", "null")]
    [InlineData("WriteRoles", "\"\"")]
    [InlineData("WriteRoles", "[]")]
    [InlineData("Auth", "null")]
    [InlineData("Auth", "\"\"")]
    [InlineData("Auth", "[]")]
    [InlineData("WriteAuth", "null")]
    [InlineData("WriteAuth", "\"\"")]
    [InlineData("WriteAuth", "[]")]
    public async Task AClearInAMiddleSource_IsNotRevivedByASourceAboveIt(string section, string clear)
    {
        (string Path, JsonObject Middle, KeyValuePair<string, string?>[] Top, string Expected) layers = section switch
        {
            "Roles" => ("Federation:Host:Roles", Override("Host", new JsonObject { ["Roles"] = JsonNode.Parse(clear) }),
                [Pair("Federation:Host:Roles", ""), Pair("Federation:Host:Roles:Other.Reader:0", "Patient")],
                "Federation:Host:Roles is missing or invalid."),
            "WriteRoles" => ("Federation:Host:WriteRoles", Override("Host", new JsonObject { ["WriteRoles"] = JsonNode.Parse(clear) }),
                [Pair("Federation:Host:WriteRoles", ""), Pair("Federation:Host:WriteRoles:Other.Writer:0", "Patient")],
                "Federation:Host:WriteRoles is missing or invalid."),
            "Auth" => ("Federation:Shards:0:Auth", Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = JsonNode.Parse(clear) } }),
                [Pair("Federation:Shards:0:Auth", ""), Pair("Federation:Shards:0:Auth:Resource", "https://fhir.example")],
                "Federation:Shards:0:Auth: must be an object holding the credential's settings."),
            _ => ("Federation:Shards:0:WriteAuth", Override("Shards", new JsonObject { ["0"] = new JsonObject { ["WriteAuth"] = JsonNode.Parse(clear) } }),
                [Pair("Federation:Shards:0:WriteAuth", ""), Pair("Federation:Shards:0:WriteAuth:ClientId", "federation-writer")],
                "Federation:Shards:0:WriteAuth: must be an object holding the write credential's settings."),
        };
        (_, JsonObject middle, KeyValuePair<string, string?>[] top, string expected) = layers;

        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            await using WebApplication host = Build(middle, writes: section.StartsWith("Write", StringComparison.Ordinal), top);
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.Message.ShouldBe(expected);
    }

    /// <summary>
    /// A source that reports the section with an empty value and children of its own (as the command line does) is that
    /// source's group, not an override: it merges with the sources below it.
    /// </summary>
    [Fact]
    public void ASourceWithAnEmptyParentValueAndItsOwnChildren_StillMerges()
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(Settings(("Federation:Host:Roles:Federation.Reader:0", "Patient")))
            .AddInMemoryCollection([KeyValuePair.Create("Federation:Host:Roles", (string?)""), KeyValuePair.Create("Federation:Host:Roles:Other.Reader:0", (string?)"Observation")])
            .Build();

        SearchHostSettings.Read(configuration).ShouldNotBeNull().RoleGrants.Keys.ShouldBe(["Federation.Reader", "Other.Reader"], ignoreOrder: true);
    }

    /// <summary>The same source without children of its own overrides the grants below it.</summary>
    [Fact]
    public void ASourceWithOnlyAnEmptyParentValue_Overrides()
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(Settings(("Federation:Host:Roles:Federation.Reader:0", "Patient")))
            .AddInMemoryCollection([KeyValuePair.Create("Federation:Host:Roles", (string?)"")])
            .Build();

        Should.Throw<InvalidOperationException>(() => SearchHostSettings.Read(configuration)).Message.ShouldBe("Federation:Host:Roles is missing or invalid.");
    }

    private static IEnumerable<KeyValuePair<string, string?>> Settings(params (string Key, string Value)[] extra) =>
    [
        KeyValuePair.Create("Federation:Host:PublicBaseUrl", (string?)"https://fhir.example.test/federation"),
        KeyValuePair.Create("Federation:Host:Authority", (string?)"https://login.example.test/tenant"),
        KeyValuePair.Create("Federation:Host:Issuer", (string?)"https://login.example.test/tenant/v2.0"),
        KeyValuePair.Create("Federation:Host:Audience", (string?)"api://federation"),
        .. extra.Select(e => KeyValuePair.Create(e.Key, (string?)e.Value)),
    ];

    private static JsonObject Override(string section, JsonObject value) => new() { ["Federation"] = new JsonObject { [section] = value } };

    private static async Task<Exception> StartFailureAsync(JsonObject overrideRoot, bool writes) =>
        await Should.ThrowAsync<Exception>(async () =>
        {
            await using WebApplication host = Build(overrideRoot, writes);
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

    private static KeyValuePair<string, string?> Pair(string key, string? value) => KeyValuePair.Create(key, value);

    // A seeded host whose settings are two JSON sources: the scripted host's settings, then the override above them, and,
    // when given, an in-memory source above both.
    private static WebApplication Build(JsonObject overrideRoot, bool writes, IEnumerable<KeyValuePair<string, string?>>? top = null)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, writes);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(Json(setup.Settings).ToJsonString())));
        builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(overrideRoot.ToJsonString())));
        if (top is not null)
        {
            builder.Configuration.AddInMemoryCollection(top);
        }
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(setup.Capabilities!);
        builder.AddPrimarySearch();
        return builder.Build();
    }

    private static JsonObject Json(Dictionary<string, string?> settings)
    {
        var root = new JsonObject();
        foreach ((string key, string? value) in settings.Where(s => s.Key.StartsWith("Federation:", StringComparison.Ordinal) && s.Value is not null))
        {
            string[] segments = key.Split(':');
            JsonObject node = root;
            foreach (string segment in segments[..^1])
            {
                if (node[segment] is not JsonObject child)
                {
                    child = [];
                    node[segment] = child;
                }

                node = child;
            }

            node[segments[^1]] = value;
        }

        return root;
    }
}
