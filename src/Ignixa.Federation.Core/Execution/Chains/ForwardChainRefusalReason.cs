namespace Ignixa.Federation.Core.Execution.Chains;

/// <summary>
/// Why <see cref="ForwardChainResolver"/> refuses a plan instead of resolving it (design spec §7.5). The first five reasons,
/// and <see cref="Unauthorized"/>, are decided before any request is sent; the key and payload reasons while a chain's
/// witness searches drain; <see cref="UnspellableReference"/> after they drain, before any primary request is exposed; and
/// <see cref="RequestTooLarge"/> before the request it measures is sent.
/// </summary>
public enum ForwardChainRefusalReason
{
    /// <summary>The caller may not read the searched type or a type a chain searches, in either chain mode.</summary>
    Unauthorized,

    /// <summary>A reverse chain (<c>_has</c>), in either chain mode: this stage executes forward chains only.</summary>
    ReverseChain,

    /// <summary>An <c>_include</c>, which needs include extraction this resolver does not perform.</summary>
    Include,

    /// <summary>A <c>_revinclude</c>, which needs a reverse include search this resolver does not perform.</summary>
    RevInclude,

    /// <summary>A count-only search (<c>_summary=count</c>), which needs exact federated counting.</summary>
    CountOnly,

    /// <summary>A requested total (<c>_total</c>), which needs exact federated counting.</summary>
    Total,

    /// <summary>A <c>_sort</c>, which the unsorted executor the resolved streams feed cannot honour.</summary>
    Sort,

    /// <summary>A chain's witness searches found more distinct keys than <c>Federation:Limits:MaxChainKeys</c>.</summary>
    TooManyKeys,

    /// <summary>The witness payloads received exceed the request's remaining payload budget.</summary>
    PayloadBudgetExceeded,

    /// <summary>A witness or primary request is longer than its shard's trusted request bound.</summary>
    RequestTooLarge,

    /// <summary>
    /// A witness key has none of the forms the queried shard certified for it, such as a key whose owner certified only link
    /// base aliases for its own keys but has none. The chain is refused rather than replaced without that key.
    /// </summary>
    UnspellableReference,

    /// <summary>
    /// A token OR list the plan sends unchanged (a chain terminal or a kept predicate) has more alternatives than a shard's current
    /// <see cref="Search.SearchCertification.MaxTokenAlternatives"/>. Decided before any request is sent, by a resolver given the
    /// current capabilities.
    /// </summary>
    TooManyAlternatives,

    /// <summary>
    /// A token OR list the plan sends unchanged goes to a shard that no longer proves token alternatives at all. Decided before any
    /// request is sent, by a resolver given the current capabilities.
    /// </summary>
    AlternativesNotCertified,
}
