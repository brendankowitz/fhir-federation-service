using System.Net;
using System.Net.Sockets;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Tests.Integration.Writes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// Three read-side settings are captured while the host is built, because what consumes them is wired then: the read host
/// (caller authentication and the read grants), the catalog transport's call deadline and response limit, and the inline
/// token limit the stock Redis continuations checked. The policy copy is captured later, at start. A reload between the two
/// must not leave them disagreeing, so startup compares each with the copy and fails, path-only, when it changed.
/// </summary>
public sealed class StartupCaptureAgreementTests : IDisposable
{
    private const string Restart = "changed during startup; restart the host once its configuration is stable.";

    private readonly TcpListener _redis = new(IPAddress.Loopback, 0);
    private readonly string _variable = "AGREE_" + Guid.NewGuid().ToString("N");

    public StartupCaptureAgreementTests()
    {
        _redis.Start();
        Environment.SetEnvironmentVariable(_variable, Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_variable, null);
        _redis.Dispose();
    }

    [Theory]
    [InlineData("Federation:Host:Audience", "api://another-audience", "Federation:Host")]
    [InlineData("Federation:Host:Issuer", "https://login.example.test/another/v2.0", "Federation:Host")]
    [InlineData("Federation:Host:PublicBaseUrl", "https://fhir.example.test/elsewhere", "Federation:Host")]
    [InlineData("Federation:Host:Roles:Federation.Reader:0", "Observation", "Federation:Host")]
    [InlineData("Federation:Host:Roles:Another.Reader:0", "Patient", "Federation:Host")]
    public async Task AReloadOfTheReadHost_FailsStartup(string key, string value, string path)
    {
        OptionsValidationException failure = await Should.ThrowAsync<OptionsValidationException>(
            () => StartSeededAsync([KeyValuePair.Create(key, (string?)value)], redis: false));

        failure.Message.ShouldBe($"{path} {Restart}");
        failure.Message.ShouldNotContain(value);
    }

    [Fact]
    public async Task AReloadOfTheInlineTokenLimit_WithStockRedis_FailsStartup_WithoutDialing()
    {
        OptionsValidationException failure = await Should.ThrowAsync<OptionsValidationException>(
            () => StartSeededAsync([KeyValuePair.Create("Federation:Tokens:MaxInlineTokenBytes", (string?)"1024")], redis: true));

        failure.Message.ShouldBe($"Federation:Tokens:MaxInlineTokenBytes {Restart}");
        _redis.Pending().ShouldBeFalse();
    }

    [Fact]
    public async Task AnUnrelatedReload_StartsASeededHost()
    {
        await StartSeededAsync([KeyValuePair.Create("Federation:Writes:Comment", (string?)"reloaded")], redis: false);
    }

    [Theory]
    [InlineData("Federation:Timeouts:BackendCall", "00:00:05")]
    [InlineData("Federation:Limits:MaxResponseBytes", "1048576")]
    public async Task AReloadOfTheTransportSettings_FailsAColdStart_BeforeAnyOwnerCall(string key, string value)
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ReloadableSettings([]);

        Exception? failure = await rig.TryStartAsync(overlay: overlay, afterComposition: () => overlay.Replace([KeyValuePair.Create(key, (string?)value)]));

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe($"{key} {Restart}");
        rig.Owners.East.Requests.ShouldBeEmpty();
        rig.Owners.West.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
    }

    /// <summary>
    /// The limits are compared again when the host starts, not only when the policy copy is first resolved: a reload after
    /// the copy was resolved (the request pipeline resolves it) and before the host starts fails startup, before any owner
    /// call or credential use (#95).
    /// </summary>
    [Theory]
    [InlineData("Federation:Timeouts:BackendCall", "00:00:05")]
    [InlineData("Federation:Limits:MaxResponseBytes", "1048576")]
    public async Task AReloadOfTheTransportSettings_AfterThePolicyIsResolved_FailsStartup(string key, string value)
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ReloadableSettings([]);

        Exception? failure = await rig.TryStartAsync(overlay: overlay, beforeStart: services =>
        {
            services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty("the copy was resolved, and valid, before the reload");
            overlay.Replace([KeyValuePair.Create(key, (string?)value)]);
        });

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe($"{key} {Restart}");
        rig.Owners.East.Requests.ShouldBeEmpty();
        rig.Owners.West.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
    }

    /// <summary>
    /// A limit left at its default when the host was built, reloaded after the copy was resolved into an object (a group
    /// with children), no longer binds: the check at start keeps its subtree, so the object is refused as a change instead
    /// of its children being dropped and the default accepted.
    /// </summary>
    [Theory]
    [InlineData("Federation:Timeouts:BackendCall")]
    [InlineData("Federation:Limits:MaxResponseBytes")]
    public async Task ADefaultedLimitReloadedIntoAnObject_AfterThePolicyIsResolved_FailsStartup(string key)
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ReloadableSettings([]);

        Exception? failure = await rig.TryStartAsync(overlay: overlay, beforeStart: services =>
        {
            services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty("the copy was resolved, and valid, before the reload");
            overlay.Replace([KeyValuePair.Create($"{key}:Nested", (string?)"00:00:05")]);
        });

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe($"{key} {Restart}");
    }

    /// <summary>
    /// The security settings and the limits are read again at start inside one reload-token window and retried together:
    /// a reload of a grant or credential signalled while the limits are read is seen, so startup fails naming the changed
    /// subtree rather than accepting the grants or credentials the copy took before it.
    /// </summary>
    [Theory]
    [InlineData("Federation:Host:Roles:Federation.Reader:0", "Observation", "Federation:Host")]
    [InlineData("Federation:Shards:0:Auth:ClientId", "11111111-2222-3333-4444-555555555555", "Federation:Shards")]
    public async Task AReloadOfAGrantOrCredential_SignalledWhileTheLimitsAreRead_FailsStartup(string key, string value, string path)
    {
        await using var rig = new CatalogBackendRig();
        // The overlay holds the call deadline at its default, so the limit read reaches it (and its hook) without changing it.
        var overlay = new ScriptedSettings([KeyValuePair.Create("Federation:Timeouts:BackendCall", (string?)"00:00:10")]);

        Exception? failure = await rig.TryStartAsync(overlay: overlay, beforeStart: services =>
        {
            services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty("the copy was resolved, and valid, before the reload");
            overlay.OnRead = read =>
            {
                if (string.Equals(read, "Federation:Timeouts:BackendCall", StringComparison.OrdinalIgnoreCase))
                {
                    overlay.OnRead = null;
                    overlay.Set(key, value, signal: true);
                }
            };
        });

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe($"{path} {Restart}");
        failure.Message.ShouldNotContain(value);
        rig.Credentials.Calls.ShouldBe(0);
    }

    /// <summary>
    /// Only the limits the builder captured are read again at start: a catalog host without the stock Redis continuations
    /// never captured the inline token limit, so that setting churning cannot fail startup. (A provider that throws for it
    /// is not exercised here: the rig's own loopback router binds the whole section while the host starts.)
    /// </summary>
    [Fact]
    public async Task AnUncapturedLimitThatChurns_AfterThePolicyIsResolved_DoesNotFailStartup()
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ScriptedSettings([KeyValuePair.Create("Federation:Tokens:MaxInlineTokenBytes", (string?)"4096")]);
        int reads = 0;

        Exception? failure = await rig.TryStartAsync(overlay: overlay, beforeStart: services =>
        {
            services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty();
            overlay.OnRead = read =>
            {
                if (string.Equals(read, "Federation:Tokens:MaxInlineTokenBytes", StringComparison.OrdinalIgnoreCase))
                {
                    overlay.Set(read, (4096 + Interlocked.Increment(ref reads)).ToString(System.Globalization.CultureInfo.InvariantCulture), signal: false);
                }
            };
        });

        failure.ShouldBeNull();
    }

    // The pipeline resolved the continuation store before the reload, with the valid limit, so only startup is asserted.
    [Fact]
    public async Task AReloadOfTheInlineTokenLimit_AfterThePolicyIsResolved_FailsStartup()
    {
        OptionsValidationException failure = await Should.ThrowAsync<OptionsValidationException>(
            () => StartSeededAsync([KeyValuePair.Create("Federation:Tokens:MaxInlineTokenBytes", (string?)"1024")], redis: true, afterPolicy: true));

        failure.Message.ShouldBe($"Federation:Tokens:MaxInlineTokenBytes {Restart}");
    }

    [Fact]
    public async Task AnUnrelatedReload_StartsACatalogHost()
    {
        await using var rig = new CatalogBackendRig();
        var overlay = new ReloadableSettings([]);

        (await rig.TryStartAsync(overlay: overlay, afterComposition: () => overlay.Replace([KeyValuePair.Create("Federation:Writes:Comment", (string?)"reloaded")])))
            .ShouldBeNull();
    }

    // A seeded host built from the scripted settings, reloaded to add or change `reload` after the builder has read them.
    private async Task StartSeededAsync(IEnumerable<KeyValuePair<string, string?>> reload, bool redis, bool afterPolicy = false)
    {
        var setup = new SearchHostSetup();
        if (redis)
        {
            setup.Settings["Federation:Continuations:Redis:Host"] = "127.0.0.1";
            setup.Settings["Federation:Continuations:Redis:Port"] = ((IPEndPoint)_redis.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            setup.Settings["Federation:Continuations:Redis:PasswordEnvironmentVariable"] = _variable;
        }

        var settings = new ReloadableSettings(setup.Settings);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        ((IConfigurationBuilder)builder.Configuration).Add(settings);
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(setup.Capabilities!);
        builder.AddPrimarySearch();
        builder.AddStockRedisContinuations();
        void Reload() => settings.Replace(setup.Settings.Where(s => !reload.Any(r => string.Equals(r.Key, s.Key, StringComparison.OrdinalIgnoreCase))).Concat(reload));
        if (!afterPolicy)
        {
            Reload();
        }

        await using WebApplication host = builder.Build();
        host.UseRouting();
        host.UsePrimarySearchBudget();
        if (afterPolicy)
        {
            host.Services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty("the copy was resolved, and valid, before the reload");
            Reload();
        }

        await host.StartAsync(TestContext.Current.CancellationToken);
        host.Services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
