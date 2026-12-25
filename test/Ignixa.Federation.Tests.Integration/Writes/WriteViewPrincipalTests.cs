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
/// The registry version leaves <c>Auth</c> out, so a view can have the configured topology and still read as a shard's
/// write identity. With writes on, every view is checked against the configured write credentials before it is
/// installed (seeded at startup, published, or prepared by the proof-backed worker): one that reads as a write identity is
/// refused with a path-only error, and whatever was serving keeps serving. With writes off, nothing changes. (In catalog
/// mode the read transport's own credentials are refused earlier, at startup; see <see cref="WriteSplitCaptureTests"/>.)
/// </summary>
public sealed class WriteViewPrincipalTests
{
    private const string Conflict = "Federation:Shards:0:WriteAuth: must name a different principal from Auth.";

    // The write identity QualifiedWriteTests.Configure gives shard 0 (east), with a different resource: still the same principal.
    private static readonly AuthOptions ReadsAsTheWriter = new() { Type = "ManagedIdentity", Resource = "https://fhir-read.example", ClientId = "FEDERATION-WRITER" };

    private static readonly AuthOptions ReadsAsAnother = new() { Type = "ManagedIdentity", Resource = "https://fhir.example", ClientId = "federation-reader" };

    [Fact]
    public async Task ASeededViewThatReadsAsAWriteIdentity_FailsStartup()
    {
        InvalidOperationException failure = await Should.ThrowAsync<InvalidOperationException>(
            () => StartSeededAsync(writesEnabled: true, SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsTheWriter))));

        failure.Message.ShouldContain(Conflict);
        failure.Message.ShouldNotContain("FEDERATION-WRITER", Case.Insensitive);
        failure.Message.ShouldNotContain("fhir-read.example");
    }

    [Fact]
    public async Task ASeededViewThatReadsAsAnotherIdentity_Starts()
    {
        await StartSeededAsync(writesEnabled: true, SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsAnother)));
    }

    [Fact]
    public async Task WithWritesOff_ASeededViewThatReadsAsTheIgnoredWriteIdentity_Starts()
    {
        await StartSeededAsync(writesEnabled: false, SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsTheWriter)));
    }

    [Fact]
    public async Task ARepublishedViewThatReadsAsAWriteIdentity_IsRefused_AndTheServingViewKeepsServing()
    {
        var binding = new ScriptedReadBinding();
        using SearchHost host = Start(writesEnabled: true, binding);
        SearchCapabilities serving = host.Services.GetRequiredService<SearchCapabilities>();
        IFederationCapabilityPublisher publisher = host.Services.GetRequiredService<IFederationCapabilityPublisher>();

        InvalidOperationException failure = Should.Throw<InvalidOperationException>(
            () => publisher.Publish(SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsTheWriter))));

        failure.Message.ShouldContain(Conflict);
        (await ReadAsync(host)).Status.ShouldBe(200);
        binding.Calls.ShouldHaveSingleItem().Registry.ShouldBeSameAs(serving.Registry, "the refused view was never installed");

        SearchCapabilities another = SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsAnother));
        publisher.Publish(another);
        (await ReadAsync(host)).Status.ShouldBe(200);
        binding.Calls[^1].Registry.ShouldBeSameAs(another.Registry, "a view with distinct identities is still installed");
    }

    [Fact]
    public async Task AProofBackedViewThatReadsAsAWriteIdentity_IsRefusedWhenPrepared_AndNothingIsInstalled()
    {
        var binding = new ScriptedReadBinding();
        using SearchHost host = Start(writesEnabled: true, binding);
        var state = host.Services.GetRequiredService<PrimarySearchState>();
        PrimarySearchState.Ready serving = state.Current.ShouldNotBeNull();

        InvalidOperationException failure = Should.Throw<InvalidOperationException>(
            () => state.Prepare(SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsTheWriter)), static () => true));

        failure.Message.ShouldContain(Conflict);
        state.Current.ShouldBeSameAs(serving);
        (await ReadAsync(host)).Status.ShouldBe(200);
    }

    [Fact]
    public async Task WithWritesOff_ARepublishedViewThatReadsAsTheIgnoredWriteIdentity_IsInstalled()
    {
        var binding = new ScriptedReadBinding();
        using SearchHost host = Start(writesEnabled: false, binding);
        SearchCapabilities view = SearchWorld.Capabilities(registry: SearchWorld.RegistryWithEastAuth(ReadsAsTheWriter));

        host.Services.GetRequiredService<IFederationCapabilityPublisher>().Publish(view);

        (await ReadAsync(host)).Status.ShouldBe(200);
        binding.Calls.ShouldHaveSingleItem().Registry.ShouldBeSameAs(view.Registry);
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
