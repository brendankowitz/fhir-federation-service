using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The top-level interaction a dispatch performs, which decides how its response is classified and is frozen with its
/// <see cref="AdmissionBinding"/>.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never an interaction.")]
public enum DispatchInteraction
{
    /// <summary>A create at the reserved ID.</summary>
    Create = 1,

    /// <summary>A conditional update that cannot create; an upsert is never an update here (V1 rejects upserts).</summary>
    Update = 2,

    /// <summary>A conditional delete.</summary>
    Delete = 3,

    /// <summary>A whole frozen transaction.</summary>
    Transaction = 4,
}
