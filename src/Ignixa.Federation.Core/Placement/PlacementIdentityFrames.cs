using System.Text;
using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The only builder of the canonical framed identities given to <see cref="IPlacementKeyProtector"/>. Each layout is a
/// persisted contract in the <see cref="PlacementFraming"/> encoding: every field is a big-endian <c>uint32</c> byte
/// count followed by the field bytes, in the order given. Text fields are strict UTF-8. A frame holds stable identity
/// only, never activation, attempt, sequence, transition, time, body or a raw idempotency key.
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
    /// <returns>A <see cref="PlacementFrameKind.Ledger"/> frame.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// A text field is empty or not valid UTF-8, or <paramref name="idempotencyToken"/> is not a token.
    /// </exception>
    internal static PlacementFrame Ledger(string federation, string stableCaller, string interactionKind, string idempotencyToken) =>
        new(
            PlacementFrameKind.Ledger,
            PlacementFraming.Frame(
                Text(federation, nameof(federation)),
                Text(stableCaller, nameof(stableCaller)),
                Text(interactionKind, nameof(interactionKind)),
                Encoding.ASCII.GetBytes(EvidenceGuard.Sha256Hex(idempotencyToken, nameof(idempotencyToken)))));

    /// <summary>
    /// Wraps a placement key's canonical bytes (<see cref="PlacementKey"/>: <c>IPK1</c>, kind, scope and, for a
    /// resource key, type and id). It is the input to the <see cref="PlacementLockClass.Placement"/> lock and the
    /// subject of an <see cref="EvidenceChainKind.Assignment"/> chain. A placement key omits the shard alias by design,
    /// so it never stands in for an exact identity; use <see cref="Exact"/>.
    /// </summary>
    /// <param name="key">The placement key.</param>
    /// <returns>A <see cref="PlacementFrameKind.PlacementKey"/> frame.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    internal static PlacementFrame Placement(PlacementKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(PlacementFrameKind.PlacementKey, Convert.FromHexString(key.Value));
    }

    /// <summary>
    /// Builds the exact identity frame: shard alias, resource type, resource id, each as strict UTF-8 of its canonical
    /// value. It is the only encoder of an exact identity: the input to the <see cref="PlacementLockClass.Identity"/>
    /// lock and the subject of an <see cref="EvidenceChainKind.Identity"/> chain. The id is never case-folded.
    /// </summary>
    /// <param name="identity">The exact identity.</param>
    /// <returns>A <see cref="PlacementFrameKind.ExactIdentity"/> frame.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> is <see langword="null"/>.</exception>
    internal static PlacementFrame Exact(QualifiedIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        // The three value types admit ASCII only, so strict encoding cannot fail here.
        return new(
            PlacementFrameKind.ExactIdentity,
            PlacementFraming.Frame(
                StrictUtf8.GetBytes(identity.ShardAlias.Value),
                StrictUtf8.GetBytes(identity.Type.Value),
                StrictUtf8.GetBytes(identity.Id.Value)));
    }

    /// <summary>
    /// Builds the chain frame: stream (<c>placement</c> or <c>ledger</c>), chain kind (<c>assignment</c>,
    /// <c>identity</c> or <c>ledger</c>) and the subject frame's bytes as one field. It is the input to
    /// <see cref="IPlacementKeyProtector.ProtectRecordKey"/> and to the <see cref="PlacementLockClass.EvidenceHead"/>
    /// lock.
    /// </summary>
    /// <param name="kind">The chain kind; it fixes the stream and the subject's frame kind.</param>
    /// <param name="subject">
    /// The subject frame: from <see cref="Placement"/> for an assignment chain, from <see cref="Exact"/> for an
    /// identity chain, or from <see cref="Ledger"/> for a ledger chain.
    /// </param>
    /// <returns>A <see cref="PlacementFrameKind.Chain"/> frame.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="subject"/> is not the frame kind that <paramref name="kind"/> requires.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not defined.</exception>
    internal static PlacementFrame Chain(EvidenceChainKind kind, PlacementFrame subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        (byte[] stream, byte[] chainKind, PlacementFrameKind subjectKind) = kind switch
        {
            EvidenceChainKind.Assignment => ("placement"u8.ToArray(), "assignment"u8.ToArray(), PlacementFrameKind.PlacementKey),
            EvidenceChainKind.Identity => ("placement"u8.ToArray(), "identity"u8.ToArray(), PlacementFrameKind.ExactIdentity),
            EvidenceChainKind.Ledger => ("ledger"u8.ToArray(), "ledger"u8.ToArray(), PlacementFrameKind.Ledger),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        return subject.Kind == subjectKind
            ? new(PlacementFrameKind.Chain, PlacementFraming.Frame(stream, chainKind, subject.Bytes.ToArray()))
            : throw new ArgumentException($"A {kind} chain needs a {subjectKind} subject frame, not {subject.Kind}.", nameof(subject));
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
