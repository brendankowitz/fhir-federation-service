namespace Ignixa.Federation.Core.Placement;

/// <summary>Why <see cref="IShardRouter.Resolve"/> refused to produce a <see cref="Target"/>.</summary>
/// <remarks>
/// Values are persisted in diagnostics and mapped to HTTP status by the host; never reorder or reuse them. Only
/// <see cref="Unassigned"/> is a normal outcome: it sends a create to admission, never to a caller. The request
/// conflicts <see cref="Occupied"/>, <see cref="Retired"/>, <see cref="KeyChanged"/> and <see cref="ShardMismatch"/>, and
/// <see cref="Quarantined"/>, are reported only after every identity row the decision reads agrees with its own key's
/// assignment; a row that does not yields a persisted-data reason instead.
/// </remarks>
public enum PlacementRejectReason
{
    /// <summary>The snapshot was read for another query, registry version, generation or policy version.</summary>
    SnapshotMismatch = 0,

    /// <summary>The resource type is not in the placement policy's allowlist.</summary>
    UnsupportedType = 1,

    /// <summary>The input key's kind does not match the placement rule of its resource type.</summary>
    KeyKindMismatch = 2,

    /// <summary>
    /// An assignment names a shard that is not in the pinned registry: persisted or catalog-known state the caller did
    /// not supply (503). A caller-supplied alias that is not registered is <see cref="UnknownRequestedShard"/> instead.
    /// </summary>
    UnknownShard = 3,

    /// <summary>A replace or delete names an identity the directory does not hold.</summary>
    MissingIdentity = 4,

    /// <summary>The snapshot holds more than one row for one exact identity.</summary>
    AmbiguousIdentity = 5,

    /// <summary>The identity is reserved by an admission, or a create's destination already holds it.</summary>
    Occupied = 6,

    /// <summary>The identity is retired and cannot be written or reused.</summary>
    Retired = 7,

    /// <summary>A replace supplies a placement key other than the one stored for the identity.</summary>
    KeyChanged = 8,

    /// <summary>A create's key has no assignment yet; admission must claim one, re-read and resolve again.</summary>
    Unassigned = 9,

    /// <summary>
    /// An identity row's stored placement key has no assignment, whether the row is the one a replace or delete names
    /// or one already held at a create's destination. A router reason only: the catalog reports a missing
    /// assignment during a reservation as <see cref="PlacementUnavailableException"/>, not as a conflict.
    /// </summary>
    MissingAssignment = 10,

    /// <summary>The snapshot holds more than one assignment for one placement key.</summary>
    AmbiguousAssignment = 11,

    /// <summary>An identity row's placement epoch differs from its stored key's assignment's.</summary>
    EpochMismatch = 12,

    /// <summary>
    /// A create or reservation destination is not the shard its placement key is assigned to. The caller chose the
    /// wrong owner: a conflict (409), never a directory fault.
    /// </summary>
    ShardMismatch = 13,

    /// <summary>
    /// An identity row, whether the one a replace or delete names or one already held at a create's destination, is on a
    /// shard other than the one its stored key is assigned to. The persisted rows disagree,
    /// so the write fails closed (503) and is never redirected. Inconsistent persisted rows never map to 409, whatever
    /// the HTTP verb.
    /// </summary>
    AssignmentShardDrift = 14,

    /// <summary>
    /// A caller-supplied shard alias, the one a qualified replace or delete names or a create requests, is not in the
    /// pinned registry. A caller error (404), distinct from <see cref="UnknownShard"/>, which is persisted state.
    /// </summary>
    UnknownRequestedShard = 15,

    /// <summary>
    /// The identity a replace or delete names, or one held at a create's requested or owner destination (decided ahead
    /// of <see cref="ShardMismatch"/>), is <see cref="IdentityState.Quarantined"/>: the census found it deleted outside the federation, and only the
    /// operator procedure clears it. The host maps it to 503 with a payload-free OperationOutcome (no shard alias,
    /// identity, sentinel or quarantine reason in the body or headers) and sends no Retry-After, because no retry clears
    /// it. A router reason only, never a catalog conflict: <see cref="PlacementConflictException"/> refuses it, and the
    /// catalog reports a quarantined row as the payload-free <see cref="PlacementUnavailableException"/> (503), never as
    /// <see cref="Occupied"/> or <see cref="Retired"/>.
    /// </summary>
    Quarantined = 16,
}
