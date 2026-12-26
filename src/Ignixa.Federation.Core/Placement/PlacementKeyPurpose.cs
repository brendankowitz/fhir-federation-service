namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The purposes derived from the one federation identity key. Each has its own versioned domain in the length-prefixed
/// framing, so a value computed for one purpose never equals a value for another over the same input.
/// </summary>
/// <remarks>
/// The ledger lookup L (<see cref="LedgerLookup"/>) and the <see cref="PlacementLockClass.Ledger"/> applock
/// (<see cref="LockId"/>) are computed over the same canonical ledger frame under different domains, so they never
/// coincide. The idempotency token (<see cref="IdempotencyKey"/>) replaces the raw header in the ledger frame. The
/// caller-scope, principal and grant digests are keyed HMACs under their own versioned domains
/// (<c>Ignixa.Federation/callerScope/v1</c>, <c>/principal/v1</c>, <c>/grant/v1</c>); those purposes are not
/// defined in code yet. Replay encryption uses
/// separate keys and is not a purpose of the identity key.
/// </remarks>
internal enum PlacementKeyPurpose
{
    LockId = 1,
    RecordId = 2,
    Fingerprint = 3,
    LedgerLookup = 4,
    IdempotencyKey = 5,
}
