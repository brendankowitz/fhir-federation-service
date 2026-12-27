using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Configuration;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// What the host builder captured from configuration before the <see cref="FederationPolicy"/> copy is taken at start,
/// because what consumes it is wired while the host is built. The copy must agree with each, or startup fails.
/// </summary>
/// <param name="Host">The registered read host (caller authentication and the read grants), or <see langword="null"/> when none.</param>
/// <param name="ReadTransport">
/// Resolves the registered read transport's registry, or returns <see langword="null"/>; resolved, with writes on or off,
/// only once the write settings hold.
/// </param>
/// <param name="Transport">The catalog transport's call deadline and response limit, or <see langword="null"/> when none.</param>
/// <param name="InlineLimit">The inline token limit the stock Redis continuations checked, or <see langword="null"/> when not configured.</param>
/// <param name="Security">
/// The security capture (<c>Host</c>, <c>Writes:Enabled</c> and every <c>Shards</c> row) the read host and catalog transport were
/// built from, which the copy takes those settings from; <see langword="null"/> for a copy checked on its own.
/// </param>
/// <param name="ReadTransportRegistered">
/// Whether a read transport registry is registered, known without resolving it, so the shard checks that need no profile
/// can run (and fail) before <paramref name="ReadTransport"/> is called: <see langword="false"/> when it is known not to
/// be, so nothing is resolved; <see langword="null"/> when the container cannot say, so the configured shard rows are checked
/// and then <paramref name="ReadTransport"/> is asked, comparing only a registry it returns.
/// </param>
internal sealed record BuilderCaptures(
    SearchHostSettings? Host,
    Func<ShardRegistry?> ReadTransport,
    ShardTransportCapture? Transport,
    StockRedisContinuations.InlineLimitCapture? InlineLimit,
    ConfigurationCapture? Security = null,
    bool? ReadTransportRegistered = false)
{
    /// <summary>Gets a capture of nothing, for a copy checked on its own.</summary>
    public static BuilderCaptures None { get; } = new(null, static () => null, null, null);

    /// <summary>Gets the roles read admission grants; no write role may be one of them.</summary>
    public IEnumerable<string> ReadRoles => Host?.RoleGrants.Keys ?? [];
}
