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
}
