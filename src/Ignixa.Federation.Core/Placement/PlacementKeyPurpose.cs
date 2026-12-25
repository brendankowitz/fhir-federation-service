namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The purposes derived from the one federation identity key. Each has its own versioned domain in the length-prefixed
/// framing, so a value computed for one purpose never equals a value for another over the same input.
/// </summary>
/// <remarks>
/// The ledger lookup L is the <see cref="PlacementLockClass.Ledger"/> lock identifier, so it shares
/// <see cref="LockId"/> with its class byte as the separator. Replay encryption uses separate keys and is not a
/// purpose of the identity key.
/// </remarks>
internal enum PlacementKeyPurpose
{
    LockId = 1,
    RecordId = 2,
    Fingerprint = 3,
}
