using System.Text;
using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The canonical framed identities given to <see cref="IPlacementKeyProtector"/>. Each layout is a persisted contract
/// in the <see cref="PlacementFraming"/> encoding: every field is a big-endian <c>uint32</c> byte count followed by the
/// field bytes, in the order given. Text fields are strict UTF-8. A frame holds stable identity only, never
/// activation, attempt, sequence, transition, time, body or a raw idempotency key.
/// </summary>
internal static class PlacementIdentityFrames
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Builds the ledger frame: federation, stable caller, interaction kind, idempotency token. It is the input to
    /// <see cref="IPlacementKeyProtector.ProtectLedgerLookup"/> (L) and to the <see cref="PlacementLockClass.Ledger"/>
    /// lock, and the subject of a <see cref="EvidenceChainKind.Ledger"/> chain.
    /// </summary>
    /// <param name="federation">The nonempty federation name.</param>
    /// <param name="stableCaller">The nonempty stable caller identity.</param>
    /// <param name="interactionKind">The nonempty interaction kind.</param>
    /// <param name="idempotencyToken">
    /// The token from <see cref="IPlacementKeyProtector.ProtectIdempotencyKey"/>, 64 lowercase hex characters. The raw
    /// header is never an input. Recovery rebuilds the frame from the configured federation identity and the stable
    /// caller, interaction kind and token carried in the authenticated replay facts.
    /// </param>
    /// <returns>The frame bytes.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// A text field is empty or not valid UTF-8, or <paramref name="idempotencyToken"/> is not a token.
    /// </exception>
    internal static byte[] Ledger(string federation, string stableCaller, string interactionKind, string idempotencyToken) =>
        PlacementFraming.Frame(
            Text(federation, nameof(federation)),
            Text(stableCaller, nameof(stableCaller)),
            Text(interactionKind, nameof(interactionKind)),
            Encoding.ASCII.GetBytes(EvidenceGuard.Sha256Hex(idempotencyToken, nameof(idempotencyToken))));

    /// <summary>
    /// Builds the chain frame: stream (<c>placement</c> or <c>ledger</c>), chain kind (<c>assignment</c>,
    /// <c>identity</c> or <c>ledger</c>) and the subject's canonical framed identity as one field. It is the input to
    /// <see cref="IPlacementKeyProtector.ProtectRecordKey"/> and to the <see cref="PlacementLockClass.EvidenceHead"/>
    /// lock.
    /// </summary>
    /// <param name="kind">The chain kind; it fixes the stream.</param>
    /// <param name="subjectFrame">
    /// The nonempty subject frame: <see cref="PlacementKey"/> canonical bytes for an assignment chain, the exact
    /// identity frame (shard alias, type, id) for an identity chain, or the <see cref="Ledger"/> frame.
    /// </param>
    /// <returns>The frame bytes.</returns>
    /// <exception cref="ArgumentException"><paramref name="subjectFrame"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not defined.</exception>
    internal static byte[] Chain(EvidenceChainKind kind, ReadOnlySpan<byte> subjectFrame)
    {
        (byte[] stream, byte[] chainKind) = kind switch
        {
            EvidenceChainKind.Assignment => ("placement"u8.ToArray(), "assignment"u8.ToArray()),
            EvidenceChainKind.Identity => ("placement"u8.ToArray(), "identity"u8.ToArray()),
            EvidenceChainKind.Ledger => ("ledger"u8.ToArray(), "ledger"u8.ToArray()),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        return subjectFrame.IsEmpty
            ? throw new ArgumentException("Must not be empty.", nameof(subjectFrame))
            : PlacementFraming.Frame(stream, chainKind, subjectFrame.ToArray());
    }

    private static byte[] Text(string value, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(value, name);
        try
        {
            return StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException e)
        {
            throw new ArgumentException("Must be valid UTF-8 text.", name, e);
        }
    }
}
