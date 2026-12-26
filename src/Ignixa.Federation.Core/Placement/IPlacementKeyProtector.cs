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
/// <para>
/// <see cref="HmacPlacementKeyProtector"/> is the only supported implementer. Key custody supplies the identity-key
/// bytes to it; custody does not implement this interface. Implementations outside Core are not supported, because
/// frames are intentionally opaque (their bytes and kind are not public), which keeps the domain tags and the frame
/// encoding in one place.
/// </para>
/// <para>Implementations are thread-safe.</para>
/// </remarks>
public interface IPlacementKeyProtector
{
    /// <summary>Gets the identity-key lineage this protector computes under.</summary>
    string KeyId { get; }

    /// <summary>Computes the lock identifier for a canonical framed identity.</summary>
    /// <param name="lockClass">The lock class, which is also bound into the digest.</param>
    /// <param name="frame">
    /// The frame the class locks: <c>PlacementFrame.Ledger</c> for <see cref="PlacementLockClass.Ledger"/>,
    /// <c>PlacementFrame.Placement</c> for <see cref="PlacementLockClass.Placement"/>,
    /// <c>PlacementFrame.Exact</c> for <see cref="PlacementLockClass.Identity"/>, and
    /// <c>PlacementFrame.Chain</c> for <see cref="PlacementLockClass.EvidenceHead"/>.
    /// </param>
    /// <returns>The keyed lock identifier.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="frame"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="frame"/> is not the kind <paramref name="lockClass"/> locks.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="lockClass"/> is not a defined class.</exception>
    PlacementLockKey ProtectLock(PlacementLockClass lockClass, PlacementFrame frame);

    /// <summary>Computes the evidence record key that names one chain.</summary>
    /// <param name="chainFrame">
    /// The chain frame, built by <c>PlacementFrame.Chain</c>: the stream, the chain kind (assignment, identity
    /// or ledger) and the chain subject's frame, in that order. The <see cref="PlacementLockClass.EvidenceHead"/> lock is
    /// <see cref="ProtectLock"/> over the same frame. It identifies the chain only, so it excludes activation, attempt,
    /// sequence and transition; every record in the chain shares the key across attempts and activations.
    /// </param>
    /// <returns>64 lowercase hex characters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="chainFrame"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="chainFrame"/> is not a chain frame.</exception>
    string ProtectRecordKey(PlacementFrame chainFrame);

    /// <summary>Computes the admission fingerprint for a canonical request encoding.</summary>
    /// <param name="canonicalRequest">The nonempty canonical request bytes before substitutions.</param>
    /// <returns>64 lowercase hex characters.</returns>
    /// <exception cref="ArgumentException"><paramref name="canonicalRequest"/> is empty.</exception>
    string ProtectFingerprint(ReadOnlySpan<byte> canonicalRequest);

    /// <summary>Computes the persisted ledger lookup L for a canonical framed ledger identity.</summary>
    /// <param name="ledgerFrame">
    /// The ledger frame, built by <c>PlacementFrame.Ledger</c>: federation, stable caller, interaction kind
    /// and the idempotency token from <see cref="ProtectIdempotencyKey"/>, never the raw header.
    /// </param>
    /// <returns>64 lowercase hex characters, stored as <see cref="AdmissionBinding.LedgerKey"/>.</returns>
    /// <remarks>
    /// The <see cref="PlacementLockClass.Ledger"/> applock is <see cref="ProtectLock"/> over the same frame, a
    /// separate derivation under another domain, so the persisted index and the lock name never coincide.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="ledgerFrame"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="ledgerFrame"/> is not a ledger frame.</exception>
    string ProtectLedgerLookup(PlacementFrame ledgerFrame);

    /// <summary>Computes the idempotency token that stands in for a raw <c>Idempotency-Key</c> header.</summary>
    /// <param name="idempotencyKey">The nonempty raw header value as UTF-8, or a V6 import's deterministic chunk ID.</param>
    /// <returns>64 lowercase hex characters.</returns>
    /// <remarks>
    /// The token, not the raw header, is the last field of the ledger frame, and the authenticated replay facts must
    /// carry it. Recovery rebuilds the frame without the raw header: federation from trusted configuration (the
    /// configured federation identity, never from the facts), and stable caller, interaction kind and token from the
    /// authenticated replay facts. It then recomputes the ledger lookup and the ledger lock and rejects a mismatch.
    /// The raw header is seen only at admission and never retained.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="idempotencyKey"/> is empty.</exception>
    string ProtectIdempotencyKey(ReadOnlySpan<byte> idempotencyKey);
}
