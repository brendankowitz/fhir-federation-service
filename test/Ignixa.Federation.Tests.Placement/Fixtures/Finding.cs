namespace Ignixa.Federation.Tests.Placement.Fixtures;

internal enum FindingReason
{
    /// <summary>The observation is malformed or incomplete; nothing else about it is compared.</summary>
    InvalidArtifact,

    /// <summary>An authoritative identity appears more than once, directly or through a receipted copy beside it.</summary>
    DuplicateAuthoritativeCopy,

    /// <summary>A copy that is not authoritative appears without the identity it was copied from.</summary>
    NonAuthoritativeCopy,

    /// <summary>An expected identity is absent.</summary>
    MissingAuthoritativeCopy,

    /// <summary>An expected identity is absent while another identity with the same type and id is present.</summary>
    SameIdConflation,

    /// <summary>A key a move retired is served.</summary>
    RetiredIdentityLive,

    /// <summary>A live identity the predicate does not select appears.</summary>
    UnexpectedMatch,

    /// <summary>A reported total is lower than the authoritative cardinality.</summary>
    CountDeficit,

    /// <summary>A reported total is higher than the authoritative cardinality.</summary>
    CountExcess,
}

/// <summary>
/// One typed difference between an observation and the authoritative answer. Names only synthetic keys and counts,
/// never bodies, tokens or continuation URLs.
/// </summary>
/// <param name="Page">The 1-based page, for findings judged per page; null for search and chain rows, tallied over the whole walk.</param>
/// <param name="Key">The identity observed or missing; null for totals and malformed pages.</param>
/// <param name="Authoritative">The authoritative identity a copy or retired key stands for, when one does.</param>
/// <param name="Expected">The multiplicity or total the authoritative answer requires.</param>
/// <param name="Actual">The multiplicity or total observed.</param>
/// <param name="Detail">Why an artifact is invalid; null otherwise.</param>
internal sealed record Finding(
    Surface Surface,
    FindingReason Reason,
    int? Page,
    ResourceKey? Key,
    ResourceKey? Authoritative,
    int Expected,
    int Actual,
    string? Detail = null);
