using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Api.Writes;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Http;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// A read transport registry the host registers itself is not built from the security capture, so with writes on the
/// settings copy must describe exactly its shards, read as the same principals (<see cref="WriteSettings.TransportMismatch"/>).
/// Otherwise the transport could read a shard as an identity the write credential checks never compared, such as the
/// shard's own write identity. The stock catalog transport shares the capture and cannot fail this way, so only a
/// host-supplied registry exercises the guard.
/// </summary>
public sealed class HostSuppliedRegistryTests
{
    private const string OtherReader = "host-registry-reader-3c8e";

    /// <summary>
    /// A host-supplied registry that reads shard 0 as another principal (a user-assigned identity the settings never name,
    /// or the shard's configured write identity) fails startup with the path-only mismatch diagnostic, with writes on or
    /// off, before any owner call or credential acquisition, and the principal is not echoed. Code that registers its own
    /// transport controls its own credentials, but the gateway still refuses one that differs from the configuration.
    /// </summary>
    [Theory]
    [InlineData(OtherReader, true)]
    [InlineData("federation-writer", true)]
    [InlineData(OtherReader, false)]
    [InlineData("federation-writer", false)]
    public async Task AHostSuppliedRegistryReadingAShardAsAnotherPrincipal_FailsStartup(string readAs, bool writes)
    {
        ArgumentNullException.ThrowIfNull(readAs);
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: writes);
        var credentials = new SyntheticCredentials();

        Exception? failure = await TryStartAsync(setup, Registry(shard0ClientId: readAs), credentials);

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe(WriteSettings.TransportMismatch);
        failure.Message.ShouldNotContain(readAs);
        setup.Shards.Calls.ShouldBeEmpty("no owner is called before the mismatch fails startup");
        credentials.Calls.ShouldBe(0, "no credential is acquired before the mismatch fails startup");
    }

    /// <summary>The control: a host-supplied registry with the configured shards and read principals starts, with writes on or off.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHostSuppliedRegistryMatchingTheSettings_Starts(bool writes)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: writes);

        Exception? failure = await TryStartAsync(setup, Registry(shard0ClientId: null), new SyntheticCredentials());

        failure.ShouldBeNull();
    }

    /// <summary>
    /// A container that cannot say whether a registry is registered (it does not expose <c>IServiceProviderIsService</c>,
    /// so the startup check records "unknown") is not taken to have none: the profile-free checks run, then the registry
    /// it returns is resolved and compared, so a host-supplied registry reading a shard as another principal still fails.
    /// Not registered is the only state in which nothing is resolved.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhenTheContainerCannotSayWhatIsRegistered_TheRegistryIsStillResolvedAndCompared(bool writes)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: writes);
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(setup.Settings).Build();
        BuilderCaptures captures = BuilderCaptures.None with { Host = SearchHostSettings.Read(configuration) };
        int resolved = 0;

        FederationPolicy Capture(bool? registered, ShardRegistry registry) => FederationPolicy.Capture(
            configuration, captures with { ReadTransport = () => { resolved++; return registry; }, ReadTransportRegistered = registered });

        Capture(registered: null, Registry(shard0ClientId: OtherReader)).Failures.ShouldBe([WriteSettings.TransportMismatch]);
        Capture(registered: null, Registry(shard0ClientId: null)).Failures.ShouldBeEmpty();
        resolved.ShouldBe(2);
        Capture(registered: false, Registry(shard0ClientId: OtherReader)).Failures.ShouldBeEmpty();
        resolved.ShouldBe(2, "a registry known not to be registered is never resolved");
    }

    // A container that cannot say whether a registry is registered gets the configured rows checked before anything is resolved;
    // the failure says why a host that may register no registry was checked at all.
    [Fact]
    public void WhenTheContainerCannotSayWhatIsRegistered_AnInvalidRowIsRefusedSayingWhy_WithoutResolvingAnything()
    {
        var setup = new SearchHostSetup();
        setup.Settings["Federation:Shards:0:Profile"] = " ";
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(setup.Settings).Build();
        BuilderCaptures captures = BuilderCaptures.None with
        {
            Host = SearchHostSettings.Read(configuration),
            ReadTransport = () => throw new InvalidOperationException("the factory must not run"),
            ReadTransportRegistered = null,
        };

        FederationPolicy.Capture(configuration, captures).Failures.ShouldBe(
        [
            "Federation:Shards:0:Profile: must name a supplied backend profile (checked at startup because the service container "
                + "cannot report whether a read transport is registered).",
        ]);
    }

    [Fact]
    public void WhenTheContainerCannotSayWhatIsRegistered_AColdHostWithValidRowsAndNoRegistry_IsAccepted()
    {
        var setup = new SearchHostSetup();
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(setup.Settings).Build();
        int resolved = 0;
        BuilderCaptures captures = BuilderCaptures.None with
        {
            Host = SearchHostSettings.Read(configuration),
            ReadTransport = () => { resolved++; return null; },
            ReadTransportRegistered = null,
        };

        FederationPolicy.Capture(configuration, captures).Failures.ShouldBeEmpty();
        resolved.ShouldBe(1, "the provider is asked, and has none");
    }

    // A captured limit the copy no longer agrees with is reported before a registered registry is resolved: its factory can
    // neither mask the path-only diagnostic nor run first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangedCapturedLimit_IsReportedWithoutResolvingTheRegistry(bool writes)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: writes);
        setup.Settings["Federation:Tokens:MaxInlineTokenBytes"] = "4096";

        BuilderCaptures captures = ThrowingFactory(setup) with { InlineLimit = new StockRedisContinuations.InlineLimitCapture(2048) };

        FederationPolicy.Capture(Configuration(setup), captures).Failures
            .ShouldBe(["Federation:Tokens:MaxInlineTokenBytes changed during startup; restart the host once its configuration is stable."]);
    }

    /// <summary>
    /// A container that implements <see cref="IServiceProviderIsService"/> itself, without returning it from
    /// <see cref="IServiceProvider.GetService"/>, still reports what is registered: a cold host with an invalid shard row and
    /// no registry is treated as the stock host treats it, with no profile-free refusal.
    /// </summary>
    [Fact]
    public void AContainerThatIsItsOwnRegistrationReport_IsAskedDirectly()
    {
        var setup = new SearchHostSetup();
        setup.Settings["Federation:Shards:0:Profile"] = " ";
        IConfigurationRoot configuration = Configuration(setup);
        var services = new ServiceCollection();
        // The security capture is not what this test is about (its type is not visible here); none leaves it uncompared.
        FederationPolicy.AddStartupCheck(services, SearchHostSettings.Read(configuration)!, security: null!);
        Func<IServiceProvider, object> factory = services.Single(d => d.ServiceType == typeof(BuilderCaptures)).ImplementationFactory!;

        var captures = (BuilderCaptures)factory(new SelfReportingContainer());

        captures.ReadTransportRegistered.ShouldBe(false);
        FederationPolicy.Capture(configuration, captures).Failures.ShouldBeEmpty();
    }

    // Implements the registration report but, like some third-party containers, does not resolve it as a service.
    private sealed class SelfReportingContainer : IServiceProvider, IServiceProviderIsService
    {
        public object? GetService(Type serviceType) => null;

        public bool IsService(Type serviceType) => false;
    }

    // A numerically repeated shard key (0 and 00) is refused from the raw keys, in both write modes, before anything binds
    // the list or resolves the registry: the binder would keep both rows.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedShardIndex_IsRefusedBeforeBindingOrResolvingTheRegistry(bool writes)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: writes);
        foreach (KeyValuePair<string, string?> setting in setup.Settings.Where(s => s.Key.StartsWith("Federation:Shards:1:", StringComparison.Ordinal)).ToArray())
        {
            setup.Settings["Federation:Shards:00:" + setting.Key["Federation:Shards:1:".Length..]] = setting.Value;
        }

        // The repeated row is otherwise valid: another id, alias and base URL.
        setup.Settings["Federation:Shards:00:Id"] = "south";
        setup.Settings["Federation:Shards:00:Alias"] = "s3ut";
        setup.Settings["Federation:Shards:00:BaseUrl"] = "https://fhir-south.example.org/";

        FederationPolicy.Capture(Configuration(setup), ThrowingFactory(setup)).Failures.ShouldBe(["Federation:Shards: must not repeat an index."]);
    }

    // The policy's own checks come before the registry is resolved, so a factory cannot mask them or do work first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInvalidPolicy_IsReportedWithoutResolvingTheRegistry(bool writes)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: writes);
        setup.Settings["Federation:Limits:MaxPageSize"] = "101";

        IReadOnlyList<string> failures = FederationPolicy.Capture(Configuration(setup), ThrowingFactory(setup)).Failures;

        failures.ShouldHaveSingleItem().ShouldStartWith("Federation:Limits:MaxPageSize: ");
    }

    private static IConfigurationRoot Configuration(SearchHostSetup setup) => new ConfigurationBuilder().AddInMemoryCollection(setup.Settings).Build();

    // A registered registry whose factory must not run.
    private static BuilderCaptures ThrowingFactory(SearchHostSetup setup) => BuilderCaptures.None with
    {
        Host = SearchHostSettings.Read(Configuration(setup)),
        ReadTransport = () => throw new InvalidOperationException("the factory must not run"),
        ReadTransportRegistered = true,
    };

    // A cold host configures no shards. Not knowing whether a registry is registered must not make the empty list an error:
    // the provider is asked, and only a registry it returns is compared.
    [Fact]
    public void WhenTheContainerCannotSayWhatIsRegistered_AColdHostWithoutShardsOrARegistry_IsAccepted()
    {
        var setup = new SearchHostSetup();
        foreach (string key in setup.Settings.Keys.Where(key => key.StartsWith("Federation:Shards:", StringComparison.Ordinal)).ToArray())
        {
            setup.Settings.Remove(key);
        }

        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(setup.Settings).Build();
        BuilderCaptures captures = BuilderCaptures.None with { Host = SearchHostSettings.Read(configuration) };
        int resolved = 0;

        FederationPolicy Capture(bool? registered, ShardRegistry? registry) => FederationPolicy.Capture(
            configuration, captures with { ReadTransport = () => { resolved++; return registry; }, ReadTransportRegistered = registered });

        Capture(registered: null, registry: null).Failures.ShouldBeEmpty();
        resolved.ShouldBe(1, "the provider is asked, and has none");
        Capture(registered: null, Registry(shard0ClientId: null)).Failures.ShouldBe([WriteSettings.TransportMismatch]);
        resolved.ShouldBe(2);
        Capture(registered: true, Registry(shard0ClientId: null)).Failures.ShouldNotBeEmpty("a known registry needs configured shards");
        resolved.ShouldBe(2, "the shard-list failure is reported before a known registry is resolved");
    }

    // The fixture's two shards (SearchWorld), with shard 0 read as a user-assigned identity when a client id is given.
    private static ShardRegistry Registry(string? shard0ClientId)
    {
        ShardOptions[] shards =
        [
            Shard("east", "k7q2", "https://fhir-east.example.org/", SearchWorld.PostCapable, shard0ClientId),
            Shard("west", "p9xm", "https://fhir-west.example.org/", SearchWorld.GetOnly, clientId: null),
        ];
        return ShardRegistry.Create(shards, [SearchWorld.PostCapable, SearchWorld.GetOnly]);

        static ShardOptions Shard(string id, string alias, string baseUrl, BackendProfile profile, string? clientId) => new()
        {
            Id = id,
            Alias = alias,
            BaseUrl = baseUrl,
            Profile = profile.Name,
            Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example", ClientId = clientId },
        };
    }

    /// <summary>Starts a seeded host with the registry registered as its read transport's; returns the startup failure, if any.</summary>
    private static async Task<Exception?> TryStartAsync(SearchHostSetup setup, ShardRegistry registry, SyntheticCredentials credentials)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(setup.Capabilities!);
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton<IShardCredentialProvider>(credentials);
        builder.AddPrimarySearch();
        await using WebApplication host = builder.Build();
        host.UseRouting();
        try
        {
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
            return null;
        }
        catch (OptionsValidationException failure)
        {
            return failure;
        }
    }
}
