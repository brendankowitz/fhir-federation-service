using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Shards;

/// <summary>
/// A write behaviour of a backend that the federation may rely on to settle a dispatch outcome once
/// <see cref="WriteProfileManifest"/> marks it <see cref="CapabilityStatus.Certified"/>.
/// </summary>
/// <remarks>
/// Every member settles toward Applied, or toward a reported no-op. None can express that a monotonic write did not
/// apply: no backend behaviour proves a dispatch had no effect, so DefinitelyNotApplied has no capability and comes
/// only from the holder's NotSent or a covering fence plus drained history.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never a valid capability.")]
public enum WriteCapability
{
    /// <summary>
    /// A conditional delete's success status is attributable to this request. Certifying it asserts both that the
    /// backend enforces the <c>If-Match</c> version atomically on <c>DELETE</c>, and that it answers success only when
    /// this request performed the deletion, never for a resource that was already deleted. Without it a delete
    /// <c>200</c> or <c>204</c>, alone or inside a transaction, is indeterminate.
    /// </summary>
    Delete = 1,

    /// <summary>
    /// A read showing the successor of the <c>If-Match</c> version, attributed to this dispatch, proves the update
    /// applied.
    /// </summary>
    MonotonicIfMatchUpdateApplied = 2,

    /// <summary>
    /// Reserved. The observation is not defined yet: the sentinel is a catalog reservation used in a search criterion,
    /// not an attribution marker stored at the create target, so no backend read of it has a defined meaning. No proof
    /// class consumes it, and certifying it settles nothing until a later spec defines that observation.
    /// </summary>
    MonotonicSentinelCreateApplied = 3,

    /// <summary>A read showing every frozen entry's effect, attributed to this dispatch, proves the transaction applied.</summary>
    MonotonicTransactionApplied = 4,

    /// <summary>The backend attributably reports that a dispatch succeeded without changing anything.</summary>
    BackendNoOpAttribution = 5,
}
