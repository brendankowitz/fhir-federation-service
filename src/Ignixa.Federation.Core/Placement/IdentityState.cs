using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>The lifecycle of a qualified identity in the placement directory.</summary>
/// <remarks>
/// Transitions are Reserved to Committed on create proof and Committed to Retired on delete proof. A reservation is
/// never released and a retired identity is never reused. A <see cref="SentinelId"/> has no transition: it stays
/// Reserved permanently, and <see cref="IdentityRecord"/> cannot hold it in any other state.
/// </remarks>
public enum IdentityState
{
    /// <summary>An admission holds the identity; the resource may or may not exist on the shard yet.</summary>
    [SuppressMessage("Naming", "CA1700:Do not name enum values 'Reserved'", Justification = "A reservation is the domain state, not a placeholder; the name is part of the persisted contract.")]
    Reserved = 0,

    /// <summary>The resource is proven to exist on the shard.</summary>
    Committed = 1,

    /// <summary>The resource is proven deleted; the identity stays blocked.</summary>
    Retired = 2,
}
