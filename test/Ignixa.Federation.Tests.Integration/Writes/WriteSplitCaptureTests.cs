using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Api.Writes;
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

        failure.Message.ShouldBe(Overlap);
    }

    /// <summary>
    /// In catalog mode the read transport's registry is built while the host is built. Built with shard 0 reading as
    /// <c>federation-writer-0</c> (its write identity), then reloaded so the policy copy reads as another client: the
    /// transport still reads as the write identity, so startup fails.
    /// </summary>
    [Fact]
    public async Task AReloadThatHidesAReadIdentityEqualToTheWriteIdentity_FailsStartup_AgainstTheReadTransport()
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ReloadableSettings([KeyValuePair.Create("Federation:Shards:0:Auth:ClientId", (string?)"federation-writer-0")]);

        Exception failure = await rig.StartFailureAsync(
            setup => setup.Settings["Federation:Writes:Enabled"] = "true",
            overlay,
            () => overlay.Replace([KeyValuePair.Create("Federation:Shards:0:Auth:ClientId", (string?)"other-reader")]));

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe("Federation:Shards:0:WriteAuth: must name a different principal from Auth.");
    }

    /// <summary>
    /// As above, but the reload also renames shard 0, so the policy copy's shard is not in the transport by id and its
    /// credential cannot be compared with the transport's: a configured shard the transport was not built with fails
    /// startup, path-only, before the transport can contact that owner as the write identity.
    /// </summary>
    [Fact]
    public async Task AReloadThatRenamesAShardAndHidesItsReadIdentity_FailsStartup_AgainstTheReadTransport()
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ReloadableSettings([KeyValuePair.Create("Federation:Shards:0:Auth:ClientId", (string?)"federation-writer-0")]);

        Exception failure = await rig.StartFailureAsync(
            setup => setup.Settings["Federation:Writes:Enabled"] = "true",
            overlay,
            () => overlay.Replace(
            [
                KeyValuePair.Create("Federation:Shards:0:Id", (string?)"renamed-owner"),
                KeyValuePair.Create("Federation:Shards:0:Auth:ClientId", (string?)"other-reader"),
            ]));

        string message = failure.ShouldBeOfType<OptionsValidationException>().Message;
        message.ShouldBe("Federation:Shards:0:Id: must name a shard the read transport was built with.");
        message.ShouldNotContain("renamed-owner");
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
