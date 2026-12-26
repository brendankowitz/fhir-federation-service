using Ignixa.Federation.Api.Authentication;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Tests.Integration.Writes;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The security configuration (<c>Federation:Host</c>, <c>Federation:Writes:Enabled</c> and every <c>Federation:Shards</c> row) is
/// captured once, when search is composed, and everything is built from that capture: caller authentication, the read
/// grants, the catalog transport and the policy. Nothing reads those settings from configuration again, except one check
/// when the host starts, which reads them with the same reader and fails startup if they differ from the capture. After
/// startup a reload changes none of them: they need a restart.
/// </summary>
public sealed class SecurityCaptureTests
{
    private const string Restart = "changed during startup; restart the host once its configuration is stable.";
    private const string LaterAudience = "api://later-audience-91c4";
    private const string LaterClientId = "later-reader-5e7d";

    /// <summary>
    /// A covered change after the capture, by a source added after search was composed or by a signalled reload before the
    /// host starts, fails startup naming only the subtree, with writes on and off. Caller authentication and the read grants
    /// were built from the capture; no value appears in the failure or the logs.
    /// </summary>
    [Theory]
    [InlineData("provider", false, "Federation:Host:Audience", LaterAudience, "Federation:Host")]
    [InlineData("provider", true, "Federation:Host:Audience", LaterAudience, "Federation:Host")]
    [InlineData("provider", false, "Federation:Shards:0:Auth:ClientId", LaterClientId, "Federation:Shards")]
    [InlineData("provider", true, "Federation:Shards:0:Auth:ClientId", LaterClientId, "Federation:Shards")]
    [InlineData("provider", false, "Federation:Writes:Enabled", "true", "Federation:Writes:Enabled")]
    [InlineData("provider", true, "Federation:Writes:Enabled", "false", "Federation:Writes:Enabled")]
    [InlineData("reload", false, "Federation:Host:Audience", LaterAudience, "Federation:Host")]
    [InlineData("reload", true, "Federation:Host:Audience", LaterAudience, "Federation:Host")]
    [InlineData("reload", false, "Federation:Shards:0:Auth:ClientId", LaterClientId, "Federation:Shards")]
    [InlineData("reload", true, "Federation:Shards:0:Auth:ClientId", LaterClientId, "Federation:Shards")]
    [InlineData("reload", false, "Federation:Writes:Enabled", "true", "Federation:Writes:Enabled")]
    [InlineData("reload", true, "Federation:Writes:Enabled", "false", "Federation:Writes:Enabled")]
    [InlineData("provider", false, "Federation:Host:Roles:Later.Reader:0", "Organization", "Federation:Host")]
    [InlineData("provider", true, "Federation:Host:Roles:Later.Reader:0", "Organization", "Federation:Host")]
    [InlineData("reload", false, "Federation:Host:Roles:Later.Reader:0", "Organization", "Federation:Host")]
    [InlineData("reload", true, "Federation:Host:Roles:Later.Reader:0", "Organization", "Federation:Host")]
    public async Task ACoveredChangeAfterTheCapture_FailsStartup_AndTheConsumersKeepTheCapture(
        string how, bool writes, string key, string value, string path)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, writes);
        var settings = new ReloadableSettings(setup.Settings);
        using var logs = new CapturedLogs();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        ((IConfigurationBuilder)builder.Configuration).Add(settings);
        builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(setup.Capabilities!);
        builder.AddPrimarySearch();
        if (how == "provider")
        {
            builder.Configuration.AddInMemoryCollection([KeyValuePair.Create(key, (string?)value)]);
        }
        else
        {
            settings.Replace(setup.Settings.Where(s => !string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase)).Append(KeyValuePair.Create(key, (string?)value)));
        }

        await using WebApplication host = builder.Build();
        host.Services.GetRequiredService<SearchHostSettings>().Audience.ShouldBe("api://federation", "the read host was built from the capture");
        host.Services.GetRequiredService<SearchHostSettings>().RoleGrants.Keys.ShouldNotContain("Later.Reader", "the read grants were built from the capture");
        host.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(FederationCallerAuthentication.SchemeName)
            .TokenValidationParameters.ValidAudience.ShouldBe("api://federation", "caller authentication was built from the capture");
        host.UseRouting();
        OptionsValidationException failure = await Should.ThrowAsync<OptionsValidationException>(async () =>
        {
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.Message.ShouldBe($"{path} {Restart}");
        failure.ToString().ShouldNotContain(value);
        logs.Entries.ShouldAllBe(entry => !entry.Message.Contains(value));
    }

    /// <summary>
    /// In catalog mode the transport is built from the capture: a shard credential changed after search was composed, and
    /// before the catalog backend is, does not reach the transport, and startup fails before any owner call or credential use.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCatalogTransport_IsBuiltFromTheCapture(bool writes)
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ReloadableSettings([]);
        ShardAuth? transportAuth = null;

        Exception? failure = await rig.TryStartAsync(
            setup => setup.Settings["Federation:Writes:Enabled"] = writes ? "true" : "false",
            overlay,
            afterSearch: () => overlay.Replace([KeyValuePair.Create("Federation:Shards:0:Auth:ClientId", (string?)LaterClientId)]),
            beforeStart: services => transportAuth = services.GetRequiredService<ShardRegistry>().Shards[0].Auth);

        transportAuth.ShouldBeOfType<ManagedIdentityAuth>().ClientId.ShouldBeNull("the transport uses the captured, system-assigned identity");
        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe($"Federation:Shards {Restart}");
        rig.Owners.East.Requests.ShouldBeEmpty();
        rig.Owners.West.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
    }

    /// <summary>
    /// The capture taken while the host is built reads only the security settings. A setting outside them that keeps
    /// changing (and signalling reloads) while search is composed does not fail the capture: it is read at start, lazily.
    /// </summary>
    [Theory]
    [InlineData(false, "Federation:Limits:Callers:Burst")]
    [InlineData(true, "Federation:Limits:Callers:Burst")]
    [InlineData(false, "Federation:Timeouts:Request")]
    public async Task ChurnOutsideTheSecuritySettings_WhileSearchIsComposed_DoesNotFailTheCapture(bool writes, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, writes);
        var churn = new ChurningSetting(key, key.EndsWith("Burst", StringComparison.Ordinal) ? ["100", "101"] : ["00:00:30", "00:00:31"]);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(setup.Settings);
        ((IConfigurationBuilder)builder.Configuration).Add(churn);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(setup.Capabilities!);

        churn.Armed = true;
        builder.AddPrimarySearch();
        churn.Armed = false;

        churn.Reads.ShouldBe(0, "the builder capture does not read settings outside the security settings");
        await using WebApplication host = builder.Build();
        host.UseRouting();
        host.UsePrimarySearchBudget();
        await host.StartAsync(TestContext.Current.CancellationToken);
        host.Services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A host whose capture has no read host still checks the capture when it starts: a source added later that supplies a
    /// read host, or turns writes on, fails startup instead of being ignored.
    /// </summary>
    [Theory]
    [InlineData("host", "Federation:Host")]
    [InlineData("writes", "Federation:Writes:Enabled")]
    public async Task WithoutAReadHost_ACoveredChangeAfterTheCapture_FailsStartup(string change, string path)
    {
        var setup = new SearchHostSetup();
        Dictionary<string, string?> withoutHost = setup.Settings.Where(s => !s.Key.StartsWith("Federation:Host:", StringComparison.Ordinal))
            .ToDictionary(StringComparer.Ordinal);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(withoutHost);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.AddPrimarySearch();
        builder.Configuration.AddInMemoryCollection(change == "host"
            ? setup.Settings.Where(s => s.Key.StartsWith("Federation:Host:", StringComparison.Ordinal))
            : [KeyValuePair.Create("Federation:Writes:Enabled", (string?)"true")]);
        await using WebApplication host = builder.Build();

        OptionsValidationException failure = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        failure.Message.ShouldBe($"{path} {Restart}");
        host.Services.GetService<SearchHostSettings>().ShouldBeNull("search is not enabled by the check");
    }

    /// <summary>
    /// A host with no read host uses no shard row (search, the transport and writes all need a read host), so shard rows a
    /// source supplies later are not compared, and nothing is built from them.
    /// </summary>
    [Fact]
    public async Task WithoutAReadHost_ShardRowsSuppliedLater_AreUnusedAndNotCompared()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.AddPrimarySearch();
        builder.Configuration.AddInMemoryCollection([KeyValuePair.Create("Federation:Shards:0:Id", (string?)"east")]);
        await using WebApplication host = builder.Build();

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Services.GetService<SearchHostSettings>().ShouldBeNull();
        host.Services.GetService<FederationPolicy>().ShouldBeNull();
        host.Services.GetService<ShardRegistry>().ShouldBeNull();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// With no read host, the capture decides that from the host settings it reads first, in the same settle attempt, and
    /// reads no shard row: shard values that keep changing (and signalling reloads) while search is composed are never read
    /// and do not fail startup.
    /// </summary>
    [Fact]
    public async Task WithoutAReadHost_ChurningShardValuesWhileSearchIsComposed_AreNotRead()
    {
        var churn = new ChurningSetting("Federation:Shards:0:Id", ["east", "west"]);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection([KeyValuePair.Create("Federation:Shards:0:Alias", (string?)"k7q2")]);
        ((IConfigurationBuilder)builder.Configuration).Add(churn);
        builder.Services.AddSingleton(TestSpecifications.R4);

        churn.Armed = true;
        builder.AddPrimarySearch();
        await using WebApplication host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);

        churn.Reads.ShouldBe(0, "no shard value is read on a host with no read host");
        host.Services.GetService<SearchHostSettings>().ShouldBeNull();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WithoutAReadHost_AnUnchangedCapture_Starts()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection([KeyValuePair.Create("Federation:Limits:MaxPageSize", (string?)"50")]);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.AddPrimarySearch();
        await using WebApplication host = builder.Build();

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Services.GetService<SearchHostSettings>().ShouldBeNull();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>After startup a reload changes nothing the capture covers: those settings need a restart.</summary>
    [Fact]
    public async Task AfterStartup_AReloadOfCoveredSettings_ChangesNothing()
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: true);
        var settings = new ReloadableSettings(setup.Settings);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        ((IConfigurationBuilder)builder.Configuration).Add(settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(setup.Capabilities!);
        builder.AddPrimarySearch();
        await using WebApplication host = builder.Build();
        host.UseRouting();
        host.UsePrimarySearchBudget();
        await host.StartAsync(TestContext.Current.CancellationToken);
        FederationPolicy policy = host.Services.GetRequiredService<FederationPolicy>();

        settings.Replace(setup.Settings
            .Where(s => !s.Key.StartsWith("Federation:Host:Roles:", StringComparison.Ordinal)
                && s.Key is not "Federation:Host:Audience" and not "Federation:Shards:0:WriteAuth:ClientId")
            .Append(KeyValuePair.Create("Federation:Host:Audience", (string?)LaterAudience))
            .Append(KeyValuePair.Create("Federation:Shards:0:WriteAuth:ClientId", (string?)LaterClientId)));

        host.Services.GetRequiredService<FederationPolicy>().ShouldBeSameAs(policy);
        policy.Settings.ShouldContain(KeyValuePair.Create("Host:Audience", (string?)"api://federation"));
        policy.Settings.ShouldNotContain(s => s.Value == LaterClientId);
        host.Services.GetRequiredService<SearchHostSettings>().RoleGrants.ShouldNotBeEmpty();
        host.Services.GetRequiredService<SearchHostSettings>().Audience.ShouldBe("api://federation");
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A setting that, while armed, changes on every read and signals a reload, as a churning source would.</summary>
    private sealed class ChurningSetting(string key, string[] values) : IConfigurationSource
    {
        private readonly Provider _provider = new(key, values);

        public bool Armed { get => _provider.Armed; set => _provider.Armed = value; }

        public int Reads => _provider.Reads;

        public IConfigurationProvider Build(IConfigurationBuilder builder) => _provider;

        private sealed class Provider(string key, string[] values) : ConfigurationProvider
        {
            private int _next;

            public bool Armed { get; set; }

            public int Reads { get; private set; }

            public override void Load() => Data[key] = values[0];

            public override bool TryGet(string requested, out string? value)
            {
                bool found = base.TryGet(requested, out value);
                if (Armed && string.Equals(requested, key, StringComparison.OrdinalIgnoreCase))
                {
                    Reads++;
                    _next = (_next + 1) % values.Length;
                    Data[key] = values[_next];
                    OnReload();
                }

                return found;
            }
        }
    }
}
