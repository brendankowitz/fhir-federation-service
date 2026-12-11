using System.Collections.Immutable;
using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// One resource type a catalog projection keeps from the advertisement, and exactly which of its advertised declarations:
/// anything not named here is dropped, and naming something does not make it advertised.
/// </summary>
/// <param name="Type">The resource type; every shard must advertise <c>search-type</c> for it.</param>
/// <param name="PublishedCodes">The ordinary search codes that must end up in the published view, compared ordinally.</param>
/// <param name="ReferenceCodes">
/// The reference codes kept for planning. Core publishes no direct reference filter, so these are never required in the
/// published parameters; the caller proves them by planning.
/// </param>
/// <param name="Includes">The <c>searchInclude</c> values kept when advertised, compared exactly.</param>
/// <param name="RevIncludes">The <c>searchRevInclude</c> values kept when advertised, compared exactly.</param>
internal sealed record ProjectedResource(
    ResourceType Type,
    ImmutableArray<string> PublishedCodes,
    ImmutableArray<string> ReferenceCodes,
    ImmutableArray<string> Includes,
    ImmutableArray<string> RevIncludes);
