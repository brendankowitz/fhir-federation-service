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
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// With writes off, removing a write-only setting never removes what v1 would have seen. In v1 (main at 7cdd1e2) a setting
/// the options do not know is ignored but its parent stays: a shard row whose only child is unknown still binds, as a row
/// with no settings, and its missing read settings fail startup. A row whose only child is <c>WriteAuth</c> must fail the
/// same way, not vanish and let the remaining shards be admitted.
/// </summary>
/// <remarks>
/// The oracle is the same row with only an unknown property, which this branch handles exactly as v1 does. Hosts are built
/// from a JSON file and started directly, so a failure at start is observed as itself.
/// </remarks>
public sealed class WritesOffV1ParityTests
{
    /// <summary>
    /// The scripted host's two valid shards match its seed view, so only the third row decides the outcome: dropped, the
    /// configured registry would match the view and the host would start.
    /// </summary>
    [Fact]
    public async Task AShardRowWhoseOnlyChildIsWriteAuth_FailsStartupAsARowWithOnlyAnUnknownPropertyDoes()
    {
        string v1 = await SeededStartFailureAsync(root => Shards(root)["2"] = JsonNode.Parse("""{"Unknown":{"Type":"ManagedIdentity","Resource":"https://fhir.example"}}"""));
        string writesOff = await SeededStartFailureAsync(root => Shards(root)["2"] = JsonNode.Parse("""{"WriteAuth":{"Type":"ManagedIdentity","Resource":"https://fhir.example"}}"""));

        v1.ShouldContain("Federation:Shards:2:");
        writesOff.ShouldBe(v1);
    }

    [Theory]
    [InlineData("""{"Type":"ManagedIdentity","Resource":"https://fhir.example"}""")]
    [InlineData("\"typo\"")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task AShardRowWhoseOnlyChildIsAnyWriteAuthShape_FailsStartupAsInV1(string writeAuth)
    {
        string v1 = await SeededStartFailureAsync(root => Shards(root)["2"] = JsonNode.Parse("""{"Unknown":{"Type":"ManagedIdentity"}}"""));
        string writesOff = await SeededStartFailureAsync(root => Shards(root)["2"] = new JsonObject { ["WriteAuth"] = JsonNode.Parse(writeAuth) });

        writesOff.ShouldBe(v1, writeAuth);
    }

    /// <summary>
    /// A <c>Federation</c> section whose only child is <c>Writes</c> is, as in v1 with an unknown child, a host without
    /// search: it starts, configures no read host and registers no policy.
    /// </summary>
    [Theory]
    [InlineData("""{"Enabled":"false"}""")]
    [InlineData("""{"Other":"x"}""")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("\"\"")]
    public async Task AFederationSectionWhoseOnlyChildIsWrites_StartsAsAnUnconfiguredHost_AsInV1(string writes)
    {
        foreach (string child in new[] { "Writes", "Unknown" })
        {
            await using WebApplication host = Build(new JsonObject { ["Federation"] = new JsonObject { [child] = JsonNode.Parse(writes) } }, seed: false);
            host.UseRouting();
            await host.StartAsync(TestContext.Current.CancellationToken);

            host.Services.GetService<SearchHostSettings>().ShouldBeNull(child);
            host.Services.GetService<FederationPolicy>().ShouldBeNull(child);
        }
    }

    [Fact]
    public async Task TheControl_TwoValidShardsFromTheSameFile_Start()
    {
        await using WebApplication host = Build(Settings(), seed: true);
        host.UseRouting();
        host.UsePrimarySearchBudget();
        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Services.GetRequiredService<PrimarySearchState>().Current.ShouldNotBeNull();
    }

    private static async Task<string> SeededStartFailureAsync(Action<JsonObject> edit)
    {
        JsonObject root = Settings();
        edit(root);
        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            await using WebApplication host = Build(root, seed: true);

            // In Program's order: the budget middleware resolves the search state, and with it the seed, before the host starts.
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });
        return failure.Message;
    }

    private static WebApplication Build(JsonObject root, bool seed)
    {
        var setup = new SearchHostSetup();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(root.ToJsonString())));
        builder.Services.AddSingleton(TestSpecifications.R4);
        if (seed)
        {
            builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
            builder.Services.AddSingleton(setup.Capabilities!);
        }

        builder.AddPrimarySearch();
        return builder.Build();
    }

    // The scripted host's Federation settings (host, roles, two shards), as the JSON file a deployment would supply.
    private static JsonObject Settings()
    {
        var root = new JsonObject();
        foreach ((string key, string? value) in new SearchHostSetup().Settings.Where(s => s.Key.StartsWith("Federation:", StringComparison.Ordinal) && s.Value is not null))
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

    private static JsonObject Shards(JsonObject root) => (JsonObject)root["Federation"]!["Shards"]!;
}
