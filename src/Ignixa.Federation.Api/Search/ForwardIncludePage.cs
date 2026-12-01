using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Search;

/// <summary>The forward includes for one emitted page.</summary>
/// <param name="Includes">Distinct included resources in the resolver's order, none of them a match of the page.</param>
/// <param name="Outcomes">The fixed <see cref="IncludeOutcomes"/> bodies the page reports, at most one of each kind, in a stable order.</param>
internal sealed record ForwardIncludePage(IReadOnlyList<ShardEntry> Includes, IReadOnlyList<ReadOnlyMemory<byte>> Outcomes);
