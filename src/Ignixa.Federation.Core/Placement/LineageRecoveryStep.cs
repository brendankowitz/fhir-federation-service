using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The steps of a shard's lineage recovery, in their only legal order. The values are persisted tags and never change.
/// </summary>
/// <remarks>Each value is also the number of evidence hashes a recovery at that step carries.</remarks>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never a recovery step.")]
public enum LineageRecoveryStep
{
    /// <summary>The shard's write activation is closed; its evidence attests that no new mutation is authorized.</summary>
    Closed = 1,

    /// <summary>
    /// Old execution is excluded; its evidence attests a technical control (not a runbook step) that keeps every
    /// pre-recovery writer from reaching the backend.
    /// </summary>
    Excluded = 2,

    /// <summary>
    /// The register advanced the generation by one; its evidence is the advance request's sealed evidence. The
    /// register's durable record of this step is the advance itself, a compare-and-set on the previous generation.
    /// </summary>
    GenerationAdvanced = 3,

    /// <summary>
    /// The lineage marker was installed and observed; its evidence attests that a primary-only, authenticated
    /// observation confirmed the advanced lineage.
    /// </summary>
    WitnessVerified = 4,

    /// <summary>The recovery's evidence is sealed; its evidence is the seal over every earlier step's evidence.</summary>
    Sealed = 5,

    /// <summary>The shard may reopen; its evidence is the reopen authorization.</summary>
    Reopened = 6,
}
