using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>The lifecycle of a qualified identity in the placement directory.</summary>
/// <remarks>
/// The legal transitions are exactly these: Reserved to Committed on create proof; Committed to Retired on delete
/// proof; Committed to Quarantined on census evidence of an unexpected external delete; and Quarantined to Committed or
/// Retired, only by the fenced, audited operator procedure. A reservation is never released and a retired identity is
/// never reused. A <see cref="SentinelId"/> has no transition: it stays Reserved permanently, and
/// <see cref="IdentityRecord"/> cannot hold it in any other state. The values are persisted; never reorder or reuse them.
/// </remarks>
public enum IdentityState
{
    /// <summary>An admission holds the identity; the resource may or may not exist on the shard yet.</summary>
    [SuppressMessage("Naming", "CA1700:Do not name enum values 'Reserved'", Justification = "A reservation is the domain state, not a placeholder; the name is part of the persisted contract.")]
    Reserved = 0,

    /// <summary>The resource is proven to exist on the shard.</summary>
    Committed = 1,

    /// <summary>
    /// The resource is proven deleted, or an operator attested its deletion while clearing a quarantine; the identity
    /// stays blocked.
    /// </summary>
    Retired = 2,

    /// <summary>
    /// The census found the committed resource deleted on the shard by something other than a federation dispatch. The
    /// identity keeps its barrier and its original reservation owner, is never re-created, and never reverts on its own.
    /// The router refuses every write to it with <see cref="PlacementRejectReason.Quarantined"/>.
    /// </summary>
    /// <remarks>
    /// Entered only from <see cref="Committed"/>. Left only by the fenced, audited operator procedure: to
    /// <see cref="Committed"/> when the resource is verified present, or to <see cref="Retired"/> when the operator
    /// attests its deletion.
    /// </remarks>
    Quarantined = 3,
}
