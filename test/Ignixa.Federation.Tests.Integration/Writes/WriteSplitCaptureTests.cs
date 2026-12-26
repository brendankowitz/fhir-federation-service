using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Api.Writes;
using Ignixa.Federation.Core.Configuration;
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
/// Each write check compares a write setting with the value the read path actually uses, not with a second capture of
/// it. The host builder captures the read grants and, in catalog mode, the read transport's registry; the policy copy is
/// captured later, at start. A configuration reload between the two must not let a role read and write, or let the write
/// identity be the read identity the transport uses.
/// </summary>
public sealed class WriteSplitCaptureTests
{
    private const string Overlap = "Federation:Host:WriteRoles must not name a role that Federation:Host:Roles also names.";

    /// <summary>
    /// Built with read role <c>Federation.Reader</c> and write role <c>Federation.Writer</c>; reloaded, before start, to read
    /// role <c>Other.Reader</c> and write roles that add <c>Federation.Reader</c>. Read admission keeps the registered
    /// grants, so <c>Federation.Reader</c> would read and write: startup fails.
    /// </summary>
    [Fact]
    public async Task AReloadThatMovesTheReadRoleIntoWriteRoles_FailsStartup_AgainstTheRegisteredReadGrants()
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup);
        var settings = new ReloadableSettings(setup.Settings);
        var reloaded = setup.Settings.Where(s => !s.Key.StartsWith("Federation:Host:Roles:", StringComparison.Ordinal))
            .Append(KeyValuePair.Create("Federation:Host:Roles:Other.Reader:0", (string?)"Patient"))
            .Append(KeyValuePair.Create($"Federation:Host:WriteRoles:{SearchWorld.ReaderRole}:0", (string?)"Patient"))
            .ToList();

        Exception failure = await Should.ThrowAsync<OptionsValidationException>(async () =>
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            ((IConfigurationBuilder)builder.Configuration).Add(settings);
            builder.Services.AddSingleton(TestSpecifications.R4);
            builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
            builder.Services.AddSingleton(setup.Capabilities!);
            builder.AddPrimarySearch();
            settings.Replace(reloaded);
            await using WebApplication host = builder.Build();
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        // The reload changed the read host too, which startup also reports (#77).
        failure.ShouldBeOfType<OptionsValidationException>().Failures.ShouldBe([Overlap, FederationPolicy.ChangedDuringStartup("Federation:Host")]);
    }

    /// <summary>
    /// In catalog mode the read transport's registry is built while the host is built, from the configuration then; the
    /// policy copy is captured later, at start. With writes on, a reload in between that changes which shards there are,
    /// where they are or who reads them fails startup with one path-only message, before any owner call or credential
    /// acquisition: the copy's shards must be the transport's (the same registry version) read as the same principals.
    /// </summary>
    [Theory]
    [InlineData("swapped ids")]
    [InlineData("a changed id")]
    [InlineData("a removed shard")]
    [InlineData("an added shard")]
    [InlineData("reordered shards")]
    [InlineData("a changed base URL")]
    [InlineData("a changed profile")]
    [InlineData("a changed read identity")]
    [InlineData("an added link alias")]
    public async Task AReloadThatChangesTheShardsTheTransportWasBuiltWith_FailsStartup_BeforeAnyOwnerCall(string change)
    {
        await using var rig = new CatalogBackendRig();
        (Dictionary<string, string?> built, Dictionary<string, string?> reloaded) = Reload(rig, change);
        var overlay = new ReloadableSettings(built);

        Exception? failure = await rig.TryStartAsync(
            setup => setup.Settings["Federation:Writes:Enabled"] = "true", overlay, () => overlay.Replace(reloaded));

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe(WriteSettings.TransportMismatch);
        rig.Owners.East.Requests.ShouldBeEmpty();
        rig.Owners.West.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
    }

    /// <summary>A reload that leaves the shards, their places and their read identities as they were starts normally.</summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("an unrelated setting")]
    [InlineData("a read identity's audience only")]
    public async Task AReloadThatKeepsTheShardsTheTransportWasBuiltWith_Starts(string change)
    {
        await using var rig = new CatalogBackendRig();
        Dictionary<string, string?> reloaded = change switch
        {
            "nothing" => [],
            "an unrelated setting" => new() { ["Federation:Writes:Comment"] = "reloaded" },
            _ => new() { ["Federation:Shards:0:Auth:Resource"] = "https://synthetic-elsewhere.example" },
        };
        var overlay = new ReloadableSettings([]);

        Exception? failure = await rig.TryStartAsync(
            setup => setup.Settings["Federation:Writes:Enabled"] = "true", overlay, () => overlay.Replace(reloaded));

        failure.ShouldBeNull();
    }

    // What the builder sees (layered over the rig's settings) and what the policy copy sees after the reload.
    private static (Dictionary<string, string?> Built, Dictionary<string, string?> Reloaded) Reload(CatalogBackendRig rig, string change)
    {
        IReadOnlyList<ShardOptions> shards = rig.Owners.ShardOptions();
        Dictionary<string, string?> north = new()
        {
            ["Federation:Shards:2:Id"] = "north",
            ["Federation:Shards:2:Alias"] = "n4r7",
            ["Federation:Shards:2:BaseUrl"] = "https://fhir-north.example.org/",
            ["Federation:Shards:2:Profile"] = shards[0].Profile,
            ["Federation:Shards:2:Auth:Type"] = "ManagedIdentity",
            ["Federation:Shards:2:Auth:Resource"] = "https://synthetic.example",
            ["Federation:Shards:2:WireLimits:MaxGetTargetBytes"] = $"{CatalogBackendRig.WireLimit}",
            ["Federation:Shards:2:WireLimits:MaxPostBodyBytes"] = $"{CatalogBackendRig.WireLimit}",
        };
        return change switch
        {
            "swapped ids" => ([], new() { ["Federation:Shards:0:Id"] = shards[1].Id, ["Federation:Shards:1:Id"] = shards[0].Id }),
            "a changed id" => ([], new() { ["Federation:Shards:0:Id"] = "eastern" }),
            "a removed shard" => (north, []),
            "an added shard" => ([], north),
            "reordered shards" => ([], new()
            {
                ["Federation:Shards:0:Id"] = shards[1].Id,
                ["Federation:Shards:0:Alias"] = shards[1].Alias,
                ["Federation:Shards:0:BaseUrl"] = shards[1].BaseUrl,
                ["Federation:Shards:0:Profile"] = shards[1].Profile,
                ["Federation:Shards:1:Id"] = shards[0].Id,
                ["Federation:Shards:1:Alias"] = shards[0].Alias,
                ["Federation:Shards:1:BaseUrl"] = shards[0].BaseUrl,
                ["Federation:Shards:1:Profile"] = shards[0].Profile,
            }),
            "a changed base URL" => ([], new() { ["Federation:Shards:0:BaseUrl"] = "https://fhir-elsewhere.example.org/" }),
            "a changed profile" => ([], new() { ["Federation:Shards:0:Profile"] = shards[1].Profile }),
            "a changed read identity" => ([], new() { ["Federation:Shards:0:Auth:ClientId"] = "other-reader" }),
            _ => ([], new() { ["Federation:Shards:0:LinkBaseAliases:0"] = "https://fhir-east-alias.example.org/" }),
        };
    }

    [Fact]
    public async Task WithoutAReload_DistinctReadAndWriteIdentities_Start()
    {
        await using var rig = new CatalogBackendRig();
        using SearchHost host = await rig.StartAdmittedAsync(writesEnabled: true);

        host.Services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty();
    }

    /// <summary>
    /// v1 never resolved a registry at startup for writes, so with writes off the startup check must not resolve the read
    /// transport's registry: a custom factory for it must not run, or fail, because of write settings that are ignored.
    /// With writes on it is resolved once, to compare each write credential with it.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task TheStartupCheck_ResolvesTheReadTransport_OnlyWhenWritesAreOn(bool writesEnabled, int resolutions)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup);
        setup.Settings["Federation:Writes:Enabled"] = writesEnabled ? "true" : "false";
        int calls = 0;

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(setup.Capabilities!);
        builder.Services.AddSingleton(_ =>
        {
            Interlocked.Increment(ref calls);
            return setup.Capabilities!.Registry;
        });
        builder.AddPrimarySearch();
        await using WebApplication host = builder.Build();
        host.UseRouting();
        host.UsePrimarySearchBudget();
        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty();
        host.Services.GetRequiredService<FederationPolicy>().Writes.Enabled.ShouldBe(writesEnabled);
        calls.ShouldBe(resolutions);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
