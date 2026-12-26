using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Configuration;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Api.Search;

/// <summary>Composes the real shard backend behind <c>Federation:Backend:Mode=PrototypeCatalog</c>.</summary>
internal static class PrototypeCatalogBackendExtensions
{
    /// <summary>
    /// Registers the prototype shard backend from the <c>Federation</c> section and binds the catalog admission source,
    /// the search transport and the proxied-read binding to it; without the mode, registers nothing.
    /// </summary>
    /// <param name="builder">The application builder, after <see cref="PrimarySearchEndpoints.AddPrimarySearch"/>.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// Call it after <see cref="PrimarySearchEndpoints.AddPrimarySearch"/>, which owns the mode and host validation and so
    /// reports those failures first. All three adapters share the one registry, router and refresher the backend registers.
    /// A client-credentials shard's secret comes only from the backend's mounted secret files and a managed-identity shard
    /// uses the platform's managed identity; there is no other credential fallback, and nothing reads a secret or requests
    /// a token before a shard call.
    /// </remarks>
    /// <exception cref="Microsoft.Extensions.Options.OptionsValidationException">
    /// The shard backend settings are invalid; the failures name configuration paths, never configured values.
    /// </exception>
    /// <exception cref="InvalidOperationException">The backend mode is invalid, or a shard backend is already registered.</exception>
    public static WebApplicationBuilder AddPrototypeCatalogBackend(this WebApplicationBuilder builder)
    {
        if (!CatalogBackendSelection.IsSelected(builder.Configuration))
        {
            return builder;
        }

        // The shard rows come from the security capture AddPrimarySearch took, never from the live section, so the transport
        // reads each shard as the policy copy and the grants see it. Without one (search not composed), they are captured
        // here, once, as merged.
        ConfigurationCapture? security = ((IHostApplicationBuilder)builder).Properties.TryGetValue(typeof(ConfigurationCapture), out object? captured)
            ? (ConfigurationCapture)captured
            : null;
        builder.Services.AddPrototypeShardBackend(builder.Configuration.GetSection(FederationOptions.SectionName), security);
        builder.Services.AddSingleton<ICapabilityAdmissionSource>(services => new PrototypeCapabilityAdmissionSource(
            services.GetRequiredService<MultiShardHttpClient>(),
            services.GetRequiredService<ShardCapabilityRefresher>()));
        builder.Services.AddSingleton<IShardClientFactory>(services => new HttpShardClientFactory(services.GetRequiredService<MultiShardHttpClient>()));
        builder.Services.AddSingleton<IShardReadBinding>(services => new HttpShardReadBinding(services.GetRequiredService<MultiShardHttpClient>()));
        return builder;
    }
}
