using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Api.Search;

/// <summary>The forward includes for one emitted page.</summary>
/// <param name="Includes">Distinct included resources in the resolver's order, none of them a match of the page.</param>
/// <param name="Suppressed">Whether the caller may not read some requested include target type.</param>
/// <param name="Versioned">Whether some extracted reference named a historical version.</param>
/// <param name="Truncated">Whether a further distinct resource beyond <see cref="Includes"/> proved overflow.</param>
internal sealed record ForwardIncludePage(IReadOnlyList<ShardEntry> Includes, bool Suppressed, bool Versioned, bool Truncated)
{
    /// <summary>Gets the fixed <see cref="IncludeOutcomes"/> bodies the page reports, at most one of each kind, in a stable order.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> Outcomes => IncludeOutcomes.Of(Suppressed, Versioned, Truncated);
}
