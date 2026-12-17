using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>The evidence chain a record belongs to.</summary>
/// <remarks>The text form in a blob name and canonical body is <c>placement</c> or <c>ledger</c>.</remarks>
[SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The name is the published evidence contract; it names a chain of records, not a System.IO.Stream.")]
public enum EvidenceStream
{
    /// <summary>Assignments and identity reservations.</summary>
    Placement = 0,

    /// <summary>Idempotency-ledger intents and import chunks.</summary>
    Ledger = 1,
}
