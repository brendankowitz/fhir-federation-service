using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Api.Search;

/// <summary>Adapts the prototype catalog's evidence-backed admission to host publication.</summary>
internal sealed class PrototypeCapabilityAdmissionSource(
    MultiShardHttpClient router,
    ShardCapabilityRefresher refresher) : ICapabilityAdmissionSource
{
    public async ValueTask<CapabilityAdmission?> TryAdmitAsync(CancellationToken cancellationToken)
    {
        PrototypeBackendAdmission? admission = await PrototypeBackendCatalog.TryAdmitAsync(router, refresher, cancellationToken);
        return admission is null
            ? null
            : new CapabilityAdmission(
                admission.SearchCapabilities,
                admission.ReadableResourceTypes,
                admission.IsCurrent,
                admission.TryCommitIfCurrent);
    }
}
