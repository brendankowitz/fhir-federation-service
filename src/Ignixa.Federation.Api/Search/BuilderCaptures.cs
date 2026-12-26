using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// What the host builder captured from configuration before the <see cref="FederationPolicy"/> copy is taken at start,
/// because what consumes it is wired while the host is built. The copy must agree with each, or startup fails.
/// </summary>
/// <param name="Host">The registered read host (caller authentication and the read grants), or <see langword="null"/> when none.</param>
/// <param name="ReadTransport">
/// Resolves the catalog read transport's registry, or returns <see langword="null"/>; resolved only when writes are on.
/// </param>
/// <param name="Transport">The catalog transport's call deadline and response limit, or <see langword="null"/> when none.</param>
/// <param name="InlineLimit">The inline token limit the stock Redis continuations checked, or <see langword="null"/> when not configured.</param>
internal sealed record BuilderCaptures(
    SearchHostSettings? Host,
    Func<ShardRegistry?> ReadTransport,
    ShardTransportCapture? Transport,
    StockRedisContinuations.InlineLimitCapture? InlineLimit)
{
    /// <summary>Gets a capture of nothing, for a copy checked on its own.</summary>
    public static BuilderCaptures None { get; } = new(null, static () => null, null, null);

    /// <summary>Gets the roles read admission grants; no write role may be one of them.</summary>
    public IEnumerable<string> ReadRoles => Host?.RoleGrants.Keys ?? [];
}
