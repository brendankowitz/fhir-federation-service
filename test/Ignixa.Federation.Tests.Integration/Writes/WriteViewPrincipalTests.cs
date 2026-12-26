using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Tests.Integration.Reads;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// The registry version leaves <c>Auth</c> out, so a view can have the configured topology and still read a shard as
/// another principal: the shard's write identity, or any identity the configuration does not name. Every view is checked
/// before it is installed (seeded at startup, published, or prepared by the proof-backed worker), with writes on or off:
/// one whose read principal differs from the configured <c>Auth</c> is refused with a path-only error, and whatever was
/// serving keeps serving. The same principal under another audience is the same identity and is installed. (In catalog
/// mode the read transport's own credentials are refused earlier, at startup; see <see cref="WriteSplitCaptureTests"/>.)
/// </summary>
public sealed class WriteViewPrincipalTests
{
    private const string Differs = PrimarySearch.ViewReadPrincipalMismatch;

    // The write identity QualifiedWriteTests.Configure gives shard 0 (east), with a different resource: still the same principal.
    private static readonly AuthOptions ReadsAsTheWriter = new() { Type = "ManagedIdentity", Resource = "https://fhir-read.example", ClientId = "FEDERATION-WRITER" };

    private static readonly AuthOptions ReadsAsAnother = new() { Type = "ManagedIdentity", Resource = "https://fhir.example", ClientId = "federation-reader" };

    // The configured read principal (east's system-assigned managed identity), under another audience.
    private static readonly AuthOptions ReadsAsConfiguredForAnotherAudience = new() { Type = "ManagedIdentity", Resource = "https://another-audience.example" };

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ASeededViewThatReadsAsAnotherPrincipal_FailsStartup(bool asTheWriter, bool writesEnabled)
    {
        InvalidOperationException failure = await Should.ThrowAsync<InvalidOperationException>(
            () => StartSeededAsync(writesEnabled, SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(asTheWriter ? ReadsAsTheWriter : ReadsAsAnother))));

        failure.Message.ShouldContain(Differs);
        failure.Message.ShouldNotContain("FEDERATION-WRITER", Case.Insensitive);
        failure.Message.ShouldNotContain("federation-reader");
        failure.Message.ShouldNotContain("fhir-read.example");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASeededViewThatReadsAsTheConfiguredPrincipal_Starts_WhateverItsAudience(bool writesEnabled)
    {
        await StartSeededAsync(writesEnabled, SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsConfiguredForAnotherAudience)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARepublishedViewThatReadsAsAnotherPrincipal_IsRefused_AndTheServingViewKeepsServing(bool writesEnabled)
    {
        var binding = new ScriptedReadBinding();
        using SearchHost host = Start(writesEnabled, binding);
        SearchCapabilities serving = host.Services.GetRequiredService<SearchCapabilities>();
        IFederationCapabilityPublisher publisher = host.Services.GetRequiredService<IFederationCapabilityPublisher>();

        foreach (AuthOptions other in new[] { ReadsAsTheWriter, ReadsAsAnother })
        {
            InvalidOperationException failure = Should.Throw<InvalidOperationException>(
                () => publisher.Publish(SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(other))));
            failure.Message.ShouldContain(Differs);
        }

        (await ReadAsync(host)).Status.ShouldBe(200);
        binding.Calls.ShouldHaveSingleItem().Registry.ShouldBeSameAs(serving.Registry, "no refused view was installed");

        SearchCapabilities same = SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsConfiguredForAnotherAudience));
        publisher.Publish(same);
        (await ReadAsync(host)).Status.ShouldBe(200);
        binding.Calls[^1].Registry.ShouldBeSameAs(same.Registry, "a view reading as the configured principal is installed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProofBackedViewThatReadsAsAnotherPrincipal_IsRefusedWhenPrepared_AndNothingIsInstalled(bool writesEnabled)
    {
        var binding = new ScriptedReadBinding();
        using SearchHost host = Start(writesEnabled, binding);
        var state = host.Services.GetRequiredService<PrimarySearchState>();
        PrimarySearchState.Ready serving = state.Current.ShouldNotBeNull();

        InvalidOperationException failure = Should.Throw<InvalidOperationException>(
            () => state.Prepare(SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsTheWriter)), static () => true));

        failure.Message.ShouldContain(Differs);
        state.Current.ShouldBeSameAs(serving);
        (await ReadAsync(host)).Status.ShouldBe(200);
    }

    private static SearchHost Start(bool writesEnabled, ScriptedReadBinding binding) =>
        SearchHost.Start(setup =>
        {
            QualifiedWriteTests.Configure(setup, writesEnabled);
            setup.ConfigureServices = services => services.AddSingleton<IShardReadBinding>(binding);
        });

    private static Task<ReadResponse> ReadAsync(SearchHost host) => ReadResponse.GetAsync(host, "/shards/k7q2/Patient/dup", host.Token());

    private static async Task StartSeededAsync(bool writesEnabled, SearchCapabilities view)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, writesEnabled);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(view);
        builder.AddPrimarySearch();
        await using WebApplication host = builder.Build();
        host.UseRouting();
        host.UsePrimarySearchBudget();
        await host.StartAsync(TestContext.Current.CancellationToken);
        host.Services.GetRequiredService<PrimarySearchState>().Current.ShouldNotBeNull();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
