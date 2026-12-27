namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Why the original holder never handed its dispatch to the transport. A transport error, timeout or cancellation is
/// not a reason: the request may already have left, so it is indeterminate.
/// </summary>
internal enum NotSentReason
{
    /// <summary>The holder found the target shard closed by a fence before sending.</summary>
    FenceClosed = 1,

    /// <summary>The holder's installed dispatch epoch no longer matched the permit's epoch before sending.</summary>
    EpochMismatch = 2,

    /// <summary>The holder abandoned the send before handing it to the transport.</summary>
    HolderAbandonedBeforeHandoff = 3,
}
