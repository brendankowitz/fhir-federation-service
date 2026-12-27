using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The lock class of a <see cref="PlacementLockKey"/>. The numeric order is the canonical acquisition order:
/// ledger, then placement, then exact identity, then evidence head. The catalog lock C is always taken last.
/// </summary>
/// <remarks>
/// <para>The value is bound into every lock digest as one byte, so the values are part of the persisted format.</para>
/// <para>
/// Key classes 5 and 6 are reserved for control pending-seal keys (5 membership control, 6 dispatch-epoch control).
/// They index the pending-seal membership of control changes only and are never mutation locks, so no value of this
/// enum may ever be 5 or 6.
/// </para>
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never a valid lock class.")]
public enum PlacementLockClass
{
    /// <summary>The applock over the canonical ledger frame; the persisted ledger lookup L is a separate derivation.</summary>
    Ledger = 1,

    /// <summary>A placement key, including keys that are absent from the catalog.</summary>
    Placement = 2,

    /// <summary>An exact qualified identity, including every transaction entry.</summary>
    Identity = 3,

    /// <summary>The head of an evidence chain.</summary>
    EvidenceHead = 4,
}
