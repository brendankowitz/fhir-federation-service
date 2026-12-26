using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>A create of a resource whose placement key the host derived from validated scope.</summary>
/// <remarks>
/// For public POST the gateway ignores any client resource ID and allocates a valid opaque ID once before
/// placement. Bind it to the scoped idempotency key and original pre-substitution request fingerprint; persist
/// with admission and reservation. Keep it over restarts and recover it on replay, never allocate a second one.
/// Qualified ID-hash POST is disabled: do not sample IDs to hit a shard. V6 keeps explicit import IDs.
/// Both require certified atomic create-if-absent at that exact ID, never backend allocation or ordinary
/// upsert. Require attributable create proof for 201 and a validated shard Location; a possible send without
/// proof stays reserved and is never resent. Disable unsupported profiles. The pinned Ignixa backend provides no
/// sound create-only write, so neither POST nor V6 import create can be certified or dispatched on it.
/// For transactions preallocate all POST IDs, freeze the urn:uuid map, resolve references and reject
/// cross-shard plans before any admission mutation. Persist the map and certify the frozen transaction as
/// one atomic operation with exact conditions on every mutation and attributable whole-transaction proof.
/// </remarks>
/// <param name="Type">The resource type.</param>
/// <param name="Id">The gateway-assigned POST ID or explicit import/create-at-ID identity.</param>
/// <param name="Key">The placement key; a resource key must name the same type and id.</param>
/// <param name="RequestedShard">
/// The shard a qualified create addresses, or <see langword="null"/> for routed planning. A null shard is not an
/// unqualified instance API.
/// </param>
public sealed record CreatePlacement(ResourceType Type, ResourceId Id, PlacementKey Key, ShardAlias? RequestedShard) : PlacementInput
{
    /// <summary>Gets the resource type.</summary>
    public ResourceType Type { get; } = Type ?? throw new ArgumentNullException(nameof(Type));

    /// <summary>Gets the exact ID to reserve and create, never a client-supplied POST ID.</summary>
    public ResourceId Id { get; } = Id ?? throw new ArgumentNullException(nameof(Id));

    /// <summary>Gets the placement key.</summary>
    public PlacementKey Key { get; } = PlacementGuard.KeyFor(Key, Type, Id, nameof(Key));

    /// <summary>Gets the shard a qualified create addresses, if any.</summary>
    public ShardAlias? RequestedShard { get; } = RequestedShard;

    /// <summary>Returns a redacted description that reveals the type, key kind and requested shard but not the id.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() =>
        $"CreatePlacement {{ Type = {Type}, Id = <redacted>, Key = {Key}, RequestedShard = {RequestedShard} }}";
}
