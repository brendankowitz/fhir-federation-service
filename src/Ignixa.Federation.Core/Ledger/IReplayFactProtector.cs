namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// Authenticated encryption for the mutation ledger's replay facts: the seam between the ledger, which never stores
/// those facts unencrypted, and replay-key custody, which Core does not implement.
/// </summary>
/// <remarks>
/// <para>
/// An implementation is an AEAD (such as AES-256-GCM) over replay encryption keys, one key per positive key version.
/// <see cref="Seal"/> encrypts under the given version; <see cref="Open"/> returns plaintext only when the sealed facts
/// authenticate under that version's key and exactly the given associated data. Callers never build the associated data
/// themselves: <see cref="LedgerReplayFacts.Seal"/> and <see cref="LedgerReplayFacts.Open"/> bind it to the ledger key
/// L and the key version, so facts sealed for one record never open as another's.
/// </para>
/// <para>
/// Replay encryption keys are separate from the federation identity key behind
/// <see cref="Placement.IPlacementKeyProtector"/>. They may rotate: a new version seals new facts, and every version
/// that sealed facts still within the recovery lifetime stays able to open them. Losing a version makes the facts it
/// sealed unreadable, which recovery must treat as unavailable, never as absent.
/// </para>
/// <para>
/// When the protector seals a <see cref="Evidence.ProtectedPayload"/>, its output must be at most
/// <see cref="Evidence.ProtectedPayload.MaxSealOverheadBytes"/> longer than the plaintext;
/// <see cref="Evidence.ProtectedPayload.Seal"/> refuses a longer result.
/// That payload's associated data is built by the claim-facts envelope's codec, the same way
/// <see cref="LedgerReplayFacts"/> builds its own.
/// </para>
/// <para>
/// There is no production implementation yet: key custody needs a ruling. Until one exists no host can construct a
/// ledger store, which refuses to start without a protector. Implementations are thread-safe.
/// </para>
/// </remarks>
public interface IReplayFactProtector
{
    /// <summary>Gets the positive key version new facts are sealed under.</summary>
    int CurrentKeyVersion { get; }

    /// <summary>Encrypts and authenticates <paramref name="plaintext"/> under <paramref name="keyVersion"/>.</summary>
    /// <param name="keyVersion">The positive key version to seal under, normally <see cref="CurrentKeyVersion"/>.</param>
    /// <param name="plaintext">The encoded facts.</param>
    /// <param name="associatedData">The data the sealed facts are bound to; not encrypted and not stored in the result.</param>
    /// <returns>The sealed facts, including any nonce and tag the algorithm needs.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The version has no key, or encryption failed.</exception>
    byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData);

    /// <summary>Authenticates and decrypts <paramref name="sealedFacts"/> under <paramref name="keyVersion"/>.</summary>
    /// <param name="keyVersion">The key version the facts were sealed under.</param>
    /// <param name="sealedFacts">The output of <see cref="Seal"/>.</param>
    /// <param name="associatedData">The same associated data <see cref="Seal"/> was given.</param>
    /// <returns>The plaintext, only when authentication succeeds.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// The version has no key, or the facts do not authenticate (tampered, truncated, sealed under another version or
    /// for other associated data). No plaintext is returned.
    /// </exception>
    byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData);
}
