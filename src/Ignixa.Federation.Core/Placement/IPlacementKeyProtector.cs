namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Derives the stable keyed identifiers from the one federation identity key. Key custody stays outside Core.
/// </summary>
/// <remarks>
/// <para>
/// There is exactly one identity key, shared by every host and every activation in the recovery lineage; it is not per
/// activation, database, process or deployment. Each method is a separate purpose with its own versioned domain, so
/// identifiers for different purposes never coincide. The same key and input always give the same identifier.
/// </para>
/// <para>
/// A missing or unreadable key fails closed: an implementation never generates a key at startup, and callers never
/// treat unreadable evidence as absent or skip old evidence. A key ID that does not match the configured lineage is a
/// configuration fault (503, startup gate), not a rotation. Replacing the identity key is prohibited until a
/// migration protocol exists (closure, fence, drain, verified index migration, reactivation); there are never two
/// active lock namespaces. Wrapping keys and replay encryption keys may rotate independently.
/// </para>
/// <para>Implementations are thread-safe.</para>
/// </remarks>
public interface IPlacementKeyProtector
{
    /// <summary>Gets the identity-key lineage this protector computes under.</summary>
    string KeyId { get; }

    /// <summary>Computes the lock identifier for a canonical framed identity.</summary>
    /// <param name="lockClass">The lock class, which is also bound into the digest.</param>
    /// <param name="framedIdentity">The nonempty canonical framed identity.</param>
    /// <returns>The keyed lock identifier.</returns>
    /// <exception cref="ArgumentException"><paramref name="framedIdentity"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="lockClass"/> is not a defined class.</exception>
    PlacementLockKey ProtectLock(PlacementLockClass lockClass, ReadOnlySpan<byte> framedIdentity);

    /// <summary>Computes the evidence record key that names one chain.</summary>
    /// <param name="framedChainIdentity">
    /// The nonempty canonical framed identity of the chain: the stream and the chain subject's canonical framed
    /// identity. It identifies the chain only, so it excludes activation, attempt, sequence and transition; every record
    /// in the chain shares the key across attempts and activations.
    /// </param>
    /// <returns>64 lowercase hex characters.</returns>
    /// <exception cref="ArgumentException"><paramref name="framedChainIdentity"/> is empty.</exception>
    string ProtectRecordKey(ReadOnlySpan<byte> framedChainIdentity);

    /// <summary>Computes the admission fingerprint for a canonical request encoding.</summary>
    /// <param name="canonicalRequest">The nonempty canonical request bytes before substitutions.</param>
    /// <returns>64 lowercase hex characters.</returns>
    /// <exception cref="ArgumentException"><paramref name="canonicalRequest"/> is empty.</exception>
    string ProtectFingerprint(ReadOnlySpan<byte> canonicalRequest);

    /// <summary>Computes the persisted ledger lookup L for a canonical framed ledger identity.</summary>
    /// <param name="framedLedgerIdentity">
    /// The nonempty canonical ledger frame: federation, stable caller, interaction kind and idempotency key.
    /// </param>
    /// <returns>64 lowercase hex characters, stored as <see cref="AdmissionBinding.LedgerKey"/>.</returns>
    /// <remarks>
    /// The <see cref="PlacementLockClass.Ledger"/> applock is <see cref="ProtectLock"/> over the same frame, a
    /// separate derivation under another domain, so the persisted index and the lock name never coincide.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="framedLedgerIdentity"/> is empty.</exception>
    string ProtectLedgerLookup(ReadOnlySpan<byte> framedLedgerIdentity);
}
