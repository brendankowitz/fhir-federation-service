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
/// The capture detects reloads that are signalled, but a provider that changes without signalling, in step with both
/// reads, can still hand the policy a copy that mixes generations. The separation rules must not depend on the copy being
/// one generation: the security settings come from the one capture taken when search was composed, which caller
/// authentication, the grants and the transport were built from, and a copy whose security settings differ from it fails
/// startup. Here the copy is deliberately mixed so that it is internally consistent (its own <c>Roles</c> and <c>Auth</c>
/// would pass), and startup must still fail.
/// </summary>
public sealed class MixedCaptureSeparationTests
{
    /// <summary>
    /// The builder registers read role <c>Federation.Reader</c>. The policy copy takes <c>Roles</c> and <c>WriteRoles</c>
    /// from another generation (read <c>Other.Reader</c>, write <c>Federation.Reader</c>), which do not overlap each other,
    /// but the write role is a read grant read admission uses.
    /// </summary>
    [Fact]
    public async Task AMixedCopy_CannotGrantAWriteRoleThatReadAdmissionGrants()
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup);
        Dictionary<string, string?> built = setup.Settings.ToDictionary(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string?> other = built.Where(s => !s.Key.StartsWith("Federation:Host:Roles:", StringComparison.OrdinalIgnoreCase)
                && !s.Key.StartsWith("Federation:Host:WriteRoles:", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        other["Federation:Host:Roles:Other.Reader:0"] = "Patient";
        other[$"Federation:Host:WriteRoles:{SearchWorld.ReaderRole}:0"] = "Patient";
        var settings = new MixedSettings(built, other, ["Federation:Host:Roles", "Federation:Host:WriteRoles"]);

        OptionsValidationException failure = await Should.ThrowAsync<OptionsValidationException>(
            () => StartSeededAsync(settings, setup, setup.Capabilities!));

        // The grants were captured when search was composed; the mixed copy differs from that capture, so startup fails (#77).
        failure.Failures.ShouldBe([FederationPolicy.ChangedDuringStartup("Federation:Host")]);
    }

    /// <summary>
    /// The policy copy takes shard 0's <c>WriteAuth</c> from another generation, naming the principal the installed view
    /// reads as. The copy's own <c>Auth</c> is a different principal, so the copy alone would pass; the view does not.
    /// </summary>
    [Fact]
    public async Task AMixedCopy_CannotWriteAsTheIdentityTheInstalledViewReadsAs()
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup);
        Dictionary<string, string?> built = setup.Settings.ToDictionary(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string?> other = new(built, StringComparer.OrdinalIgnoreCase) { ["Federation:Shards:0:WriteAuth:ClientId"] = "view-reader" };
        var settings = new MixedSettings(built, other, ["Federation:Shards:0:WriteAuth"]);
        SearchCapabilities view = SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(
            new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example", ClientId = "view-reader" }));

        OptionsValidationException failure = await Should.ThrowAsync<OptionsValidationException>(() => StartSeededAsync(settings, setup, view));

        // The shard rows were captured when search was composed; the mixed copy differs from that capture (#77). Without the
        // mix, the installed view's check refuses the same identity (WriteViewPrincipalTests).
        failure.Message.ShouldBe(FederationPolicy.ChangedDuringStartup("Federation:Shards"));
    }

    /// <summary>
    /// In catalog mode the read transport is built from the builder's generation, in which shard 0 reads as
    /// <c>federation-writer-0</c>, its write identity. The policy copy takes shard 0's <c>Auth</c> (and, in the second case,
    /// its <c>Id</c>) from another generation, so the copy alone would pass; it no longer describes the transport it will
    /// read with, so startup fails.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMixedCopy_CannotWriteAsTheIdentityTheReadTransportReadsAs(bool renamed)
    {
        await using var rig = new CatalogBackendRig();
        var built = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["Federation:Shards:0:Auth:ClientId"] = "federation-writer-0" };
        var other = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["Federation:Shards:0:Auth:ClientId"] = "other-reader" };
        string[] mixed = ["Federation:Shards:0:Auth"];
        if (renamed)
        {
            other["Federation:Shards:0:Id"] = "renamed-owner";
            mixed = [.. mixed, "Federation:Shards:0:Id"];
        }

        var settings = new MixedSettings(built, other, mixed);

        Exception failure = await rig.StartFailureAsync(setup => setup.Settings["Federation:Writes:Enabled"] = "true", settings, settings.Arm);

        // The transport was built from the shard rows captured when search was composed; the mixed copy differs (#77).
        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe(FederationPolicy.ChangedDuringStartup("Federation:Shards"));
    }

    private static async Task StartSeededAsync(MixedSettings settings, SearchHostSetup setup, SearchCapabilities view)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        ((IConfigurationBuilder)builder.Configuration).Add(settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(view);
        builder.AddPrimarySearch();
        settings.Arm();
        await using WebApplication host = builder.Build();
        host.UseRouting();
        host.UsePrimarySearchBudget();
        await host.StartAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Serves <c>built</c> until armed; then, without signalling a reload, serves <c>other</c> for every key under one of
    /// <c>mixed</c> and <c>built</c> for every other key: a stable combination of two generations that never existed, which
    /// every read sees alike.
    /// </summary>
    private sealed class MixedSettings(Dictionary<string, string?> built, Dictionary<string, string?> other, IReadOnlyCollection<string> mixed)
        : IConfigurationSource
    {
        private readonly Provider _provider = new(built);

        public IConfigurationProvider Build(IConfigurationBuilder builder) => _provider;

        public void Arm() => _provider.Serve(
            built.Where(s => !Under(s.Key)).Concat(other.Where(s => Under(s.Key))));

        private bool Under(string key) => mixed.Any(prefix =>
            string.Equals(key, prefix, StringComparison.OrdinalIgnoreCase)
            || key.StartsWith(prefix + ConfigurationPath.KeyDelimiter, StringComparison.OrdinalIgnoreCase));

        private sealed class Provider(Dictionary<string, string?> initial) : ConfigurationProvider
        {
            public override void Load() => Data = new Dictionary<string, string?>(initial, StringComparer.OrdinalIgnoreCase);

            // No OnReload: the change is never signalled.
            public void Serve(IEnumerable<KeyValuePair<string, string?>> settings) =>
                Data = new Dictionary<string, string?>(settings, StringComparer.OrdinalIgnoreCase);
        }
    }
}
