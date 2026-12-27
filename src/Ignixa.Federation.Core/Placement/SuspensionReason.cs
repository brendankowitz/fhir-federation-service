using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>Why a shard's mutation authority is suspended (<see cref="MutationSuspension"/>).</summary>
/// <remarks>The values are persisted tags; never reorder or reuse them.</remarks>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never a suspension reason.")]
public enum SuspensionReason
{
    /// <summary>
    /// The census found a committed identity on the shard deleted by something other than a federation dispatch; the
    /// identity is <see cref="IdentityState.Quarantined"/>.
    /// </summary>
    ExternalDelete = 1,

    /// <summary>The shard's lineage witness does not match the lineage the register holds for it.</summary>
    LineageMismatch = 2,

    /// <summary>The shard's lineage cannot be established: the witness is missing or the register is unavailable.</summary>
    LineageUnavailable = 3,
}
