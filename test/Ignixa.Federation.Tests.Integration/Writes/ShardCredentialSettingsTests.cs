using System.Text;
using System.Text.Json.Nodes;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// A shard's <c>Auth</c> (always) and <c>WriteAuth</c> (when writes are on) are checked as written, before anything binds
/// them, on every host path: the catalog backend's strict reader at a cold start, and the policy copy a seeded host binds.
/// Only omitting a field leaves it unset; a present field must be one non-blank value, an unknown field is refused, and a
/// present section must be an object. Each problem fails startup with one path-only message, from a settings file.
/// </summary>
public sealed class ShardCredentialSettingsTests
{
    private const string Auth = "Federation:Shards:0:Auth";
    private const string WriteAuth = "Federation:Shards:0:WriteAuth";

    public static TheoryData<string> SectionShapes => ["null", "{}", "[]", "\"\"", "\"ManagedIdentity\"", "[\"ManagedIdentity\"]"];

    public static TheoryData<string, string> FieldShapes => new()
    {
        { "ClientId", "null" },
        { "ClientId", "{}" },
        { "ClientId", "[]" },
        { "ClientId", "\"\"" },
        { "ClientId", "\"   \"" },
        { "ClientId", "{\"value\":\"reader\"}" },
        { "ClientId", "[\"reader\"]" },
        { "Type", "\"\"" },
        { "Resource", "null" },
        { "TenantId", "\" \"" },
        { "SecretName", "{}" },
    };

    [Theory]
    [MemberData(nameof(SectionShapes))]
    public async Task AnAuthThatIsNotAnObject_FailsAColdStart(string shape)
    {
        (await CatalogFailureAsync(writes: false, shard => shard["Auth"] = JsonNode.Parse(shape)))
            .ShouldBe($"{Auth}: must be an object holding the credential's settings.");
    }

    [Theory]
    [MemberData(nameof(SectionShapes))]
    public async Task AnAuthThatIsNotAnObject_FailsASeededStart(string shape)
    {
        (await SeededFailureAsync(writes: false, shard => shard["Auth"] = JsonNode.Parse(shape)))
            .ShouldBe($"{Auth}: must be an object holding the credential's settings.");
    }

    [Theory]
    [MemberData(nameof(FieldShapes))]
    public async Task AnAuthFieldThatIsNotOneNonBlankValue_FailsAColdStart(string field, string shape)
    {
        (await CatalogFailureAsync(writes: false, shard => ((JsonObject)shard["Auth"]!)[field] = JsonNode.Parse(shape)))
            .ShouldBe($"{Auth}:{field}: must be a single non-blank value; omit it to leave it unset.");
    }

    [Theory]
    [MemberData(nameof(FieldShapes))]
    public async Task AnAuthFieldThatIsNotOneNonBlankValue_FailsASeededStart(string field, string shape)
    {
        (await SeededFailureAsync(writes: false, shard => ((JsonObject)shard["Auth"]!)[field] = JsonNode.Parse(shape)))
            .ShouldBe($"{Auth}:{field}: must be a single non-blank value; omit it to leave it unset.");
    }

    [Theory]
    [InlineData("Comment")]
    [InlineData("ClientID2")]
    [InlineData("type ")]
    public async Task AnUnknownAuthField_FailsBothStarts_WithoutEchoingIt(string field)
    {
        ArgumentNullException.ThrowIfNull(field);
        string cold = await CatalogFailureAsync(writes: false, shard => ((JsonObject)shard["Auth"]!)[field] = "x");
        string seeded = await SeededFailureAsync(writes: false, shard => ((JsonObject)shard["Auth"]!)[field] = "x");

        cold.ShouldBe($"{Auth}: must hold only Type, Resource, ClientId, TenantId and SecretName.");
        seeded.ShouldBe(cold);
        cold.ShouldNotContain(field.Trim(), Case.Sensitive);
    }

    /// <summary>An object of credential settings with an extra decimal key is an object with an unknown field, not an array.</summary>
    [Fact]
    public async Task AnAuthObjectWithAnExtraDecimalKey_IsAnUnknownField()
    {
        string cold = await CatalogFailureAsync(writes: false, shard => ((JsonObject)shard["Auth"]!)["0"] = "x");
        string seeded = await SeededFailureAsync(writes: false, shard => ((JsonObject)shard["Auth"]!)["0"] = "x");

        cold.ShouldBe($"{Auth}: must hold only Type, Resource, ClientId, TenantId and SecretName.");
        seeded.ShouldBe(cold);
    }

    /// <summary>
    /// With writes on, the raw credentials are checked before any shard is bound or compared with the read transport: a
    /// reload that blanks a read credential field reports that field alone, not a transport mismatch as well.
    /// </summary>
    [Fact]
    public async Task WithWritesOn_AReloadThatBlanksAnAuthField_ReportsOnlyTheField()
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ReloadableSettings([]);

        Exception? failure = await rig.TryStartAsync(
            setup => setup.Settings["Federation:Writes:Enabled"] = "true",
            overlay,
            () => overlay.Replace([KeyValuePair.Create("Federation:Shards:0:Auth:Type", (string?)"")]));

        failure.ShouldBeOfType<OptionsValidationException>().Failures.ShouldBe([$"{Auth}:Type: must be a single non-blank value; omit it to leave it unset."]);
        rig.Owners.East.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(SectionShapes))]
    public async Task WithWritesOn_AWriteAuthThatIsNotAnObject_FailsAColdStart(string shape)
    {
        (await CatalogFailureAsync(writes: true, shard => shard["WriteAuth"] = JsonNode.Parse(shape)))
            .ShouldBe($"{WriteAuth}: must be an object holding the write credential's settings.");
    }

    [Theory]
    [MemberData(nameof(FieldShapes))]
    public async Task WithWritesOn_AWriteAuthFieldThatIsNotOneNonBlankValue_FailsAColdStart(string field, string shape)
    {
        (await CatalogFailureAsync(writes: true, shard => ((JsonObject)shard["WriteAuth"]!)[field] = JsonNode.Parse(shape)))
            .ShouldBe($"{WriteAuth}:{field}: must be a single non-blank value; omit it to leave it unset.");
    }

    [Fact]
    public async Task WithWritesOn_AnUnknownWriteAuthField_FailsBothStarts()
    {
        string cold = await CatalogFailureAsync(writes: true, shard => ((JsonObject)shard["WriteAuth"]!)["Comment"] = "x");
        string seeded = await SeededFailureAsync(writes: true, shard => ((JsonObject)shard["WriteAuth"]!)["Comment"] = "x");

        cold.ShouldBe($"{WriteAuth}: must hold only Type, Resource, ClientId, TenantId and SecretName.");
        seeded.ShouldBe(cold);
    }

    /// <summary>With writes off, <c>WriteAuth</c> is not read at all, as in #73, whatever it holds.</summary>
    [Theory]
    [InlineData("{\"Comment\":\"x\"}")]
    [InlineData("{\"Type\":\"ManagedIdentity\",\"ClientId\":\"\"}")]
    [InlineData("null")]
    public async Task WithWritesOff_AnyWriteAuth_IsIgnored(string shape)
    {
        await using var rig = new CatalogBackendRig { EditSettingsFile = root => Shard(root)["WriteAuth"] = JsonNode.Parse(shape) };

        (await rig.TryStartAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task TheControl_WellFormedCredentials_StartBothWays()
    {
        await using var rig = new CatalogBackendRig();
        (await rig.TryStartAsync(setup => setup.Settings["Federation:Writes:Enabled"] = "true")).ShouldBeNull();

        await using WebApplication host = Seeded(writes: true, _ => { });
        host.UseRouting();
        host.UsePrimarySearchBudget();
        await host.StartAsync(TestContext.Current.CancellationToken);
        host.Services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty();
    }

    private static JsonObject Shard(JsonObject root) => (JsonObject)root["Federation"]!["Shards"]!["0"]!;

    private static async Task<string> CatalogFailureAsync(bool writes, Action<JsonObject> editShard)
    {
        await using var rig = new CatalogBackendRig { EditSettingsFile = root => editShard(Shard(root)) };
        Exception failure = await rig.StartFailureAsync(setup => setup.Settings["Federation:Writes:Enabled"] = writes ? "true" : "false");
        rig.Owners.East.Requests.ShouldBeEmpty();
        rig.Owners.West.Requests.ShouldBeEmpty();
        return failure.ShouldBeOfType<OptionsValidationException>().Message;
    }

    private static async Task<string> SeededFailureAsync(bool writes, Action<JsonObject> editShard)
    {
        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            await using WebApplication host = Seeded(writes, editShard);
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });
        return failure.ShouldBeOfType<OptionsValidationException>().Message;
    }

    // A seeded host whose settings come from one JSON file: the scripted host's settings, with shard 0's write identity.
    private static WebApplication Seeded(bool writes, Action<JsonObject> editShard)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, writes);
        var root = new JsonObject();
        foreach ((string key, string? value) in setup.Settings.Where(s => s.Key.StartsWith("Federation:", StringComparison.Ordinal) && s.Value is not null))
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

        editShard(Shard(root));
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(root.ToJsonString())));
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(setup.Capabilities!);
        builder.AddPrimarySearch();
        return builder.Build();
    }
}
