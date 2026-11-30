namespace Ignixa.Federation.Api.Continuations;

/// <summary>The result of encoding or decoding a sorted checkpoint payload, independent of envelope redemption.</summary>
internal enum SortedSnapshotOutcome
{
    Success,
    Invalid,
    UnsupportedVersion,
    TooLarge,

    /// <summary>A participating shard is missing or changed; restart the search (HTTP 410).</summary>
    Gone,
}
