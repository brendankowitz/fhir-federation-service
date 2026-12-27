using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Shards;

/// <summary>
/// How far a backend's write capability is trusted (docs/vnext/write-placement.md, Capability status). There is no
/// zero value, so an unset status is never mistaken for either.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never a valid status.")]
public enum CapabilityStatus
{
    /// <summary>Declared but unproven. A candidate capability decides nothing: every outcome it would settle stays indeterminate.</summary>
    Candidate = 1,

    /// <summary>Proven against the pinned build. Only a certified capability can settle an outcome.</summary>
    Certified = 2,
}
