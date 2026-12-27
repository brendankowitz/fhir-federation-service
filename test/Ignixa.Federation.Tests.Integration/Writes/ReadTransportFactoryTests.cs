using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// With writes on, a registered read transport's registry is resolved only once every raw read and write credential has
/// passed its check, so a registry factory that throws (or reads the settings itself) can never replace a credential's
/// path-only failure or carry a configured value into it.
/// </summary>
public sealed class ReadTransportFactoryTests
{
    private const string Secret = "configured-value-6b1f";

    // Longer than a shard id may be.
    private const string LongId = "shard-id-much-too-long-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789-0123456789";

    [Fact]
    public async Task AThrowingRegistryFactory_IsNotResolved_WhileAReadCredentialIsMalformed()
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: true);
        setup.Settings["Federation:Shards:0:Auth:ClientId"] = " ";
        int resolved = 0;

        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(setup.Settings);
            builder.Services.AddSingleton(TestSpecifications.R4);
            builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
            builder.Services.AddSingleton(setup.Capabilities!);
            builder.Services.AddSingleton<ShardRegistry>(_ =>
            {
                resolved++;
                throw new InvalidOperationException($"The registry factory failed reading {Secret}.");
            });
            builder.AddPrimarySearch();
            await using WebApplication host = builder.Build();
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.ShouldBeOfType<OptionsValidationException>().Message
            .ShouldBe("Federation:Shards:0:Auth:ClientId: must be a single non-blank value; omit it to leave it unset.");
        failure.ToString().ShouldNotContain(Secret);
        resolved.ShouldBe(0, "the factory is not resolved while a raw credential is invalid");
    }

    /// <summary>
    /// Every shard check that needs no backend profile runs before a registered read transport's factory is resolved,
    /// with writes on or off: an over-long shard id, or a credential type no shard can use, fails startup with its path-only
    /// message, and the factory (which here throws, quoting a configured value) is never resolved (#95).
    /// </summary>
    [Theory]
    [InlineData("Federation:Shards:0:Id", LongId, "Federation:Shards:0:Id", true)]
    [InlineData("Federation:Shards:0:Id", LongId, "Federation:Shards:0:Id", false)]
    [InlineData("Federation:Shards:0:Auth:Type", "Kerberos", "Federation:Shards:0:Auth:Type", true)]
    [InlineData("Federation:Shards:0:Auth:Type", "Kerberos", "Federation:Shards:0:Auth:Type", false)]
    [InlineData("Federation:Shards:0:Profile", " ", "Federation:Shards:0:Profile", true)]
    [InlineData("Federation:Shards:0:Profile", " ", "Federation:Shards:0:Profile", false)]
    [InlineData("Federation:Shards:0:Profile", null, "Federation:Shards:0:Profile", false)]
    public async Task AThrowingRegistryFactory_IsNotResolved_WhileAShardFailsAProfileFreeCheck(string key, string? value, string path, bool writes)
    {
        ArgumentNullException.ThrowIfNull(key);
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: writes);
        if (value is null)
        {
            setup.Settings.Remove(key);
        }
        else
        {
            setup.Settings[key] = value;
        }

        int resolved = 0;

        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(setup.Settings);
            builder.Services.AddSingleton(TestSpecifications.R4);
            builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
            builder.Services.AddSingleton<ShardRegistry>(_ =>
            {
                resolved++;
                throw new InvalidOperationException($"The registry factory failed reading {Secret}.");
            });
            builder.AddPrimarySearch();
            await using WebApplication host = builder.Build();
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldStartWith($"{path}:");
        failure.ToString().ShouldNotContain(Secret);
        if (!string.IsNullOrWhiteSpace(value))
        {
            failure.ToString().ShouldNotContain(value);
        }

        resolved.ShouldBe(0, "the factory is not resolved while a profile-free shard check fails");
    }
}
