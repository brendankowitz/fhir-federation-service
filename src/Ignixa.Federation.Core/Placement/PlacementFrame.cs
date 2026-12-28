using System.Text;
using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A canonical framed identity: the only input <see cref="IPlacementKeyProtector"/> accepts for an identity-bearing
/// identifier. The public static builders (<see cref="Exact"/>, <see cref="Ledger"/>, <see cref="Placement"/> and
/// <see cref="Chain"/>) are the only way to create one, and this type owns every persisted frame layout, so no
/// provider serializes an identity itself.
/// </summary>
/// <remarks>
/// <para>
/// Each layout is a persisted contract in the <see cref="PlacementFraming"/> encoding: every field is a big-endian
/// <c>uint32</c> byte count followed by the field bytes, in the order given. Text fields are strict UTF-8. A frame
/// holds stable identity only, never activation, attempt, sequence, transition, time, body or a raw idempotency key.
/// </para>
/// <para>
/// Immutable and thread-safe. Two frames are equal when they have the same kind and the same bytes. A frame encodes
/// identity values, which can name a patient's resource, so neither the bytes nor the kind is public and
/// <see cref="ToString"/> reveals only the kind. Core's <see cref="HmacPlacementKeyProtector"/> reads them through
/// internal access; that is why it is the only supported <see cref="IPlacementKeyProtector"/>.
/// </para>
/// </remarks>
public sealed class PlacementFrame : IEquatable<PlacementFrame>
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly byte[] _bytes;

    private PlacementFrame(PlacementFrameKind kind, byte[] bytes)
    {
        Kind = kind;
        _bytes = bytes;
    }

    /// <summary>Gets which canonical framed identity this is.</summary>
    internal PlacementFrameKind Kind { get; }

    /// <summary>Gets the frame bytes, the exact input to the keyed derivation.</summary>
    internal ReadOnlySpan<byte> Bytes => _bytes;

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
    /// <returns>A ledger frame.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// A text field is empty or not valid UTF-8, or <paramref name="idempotencyToken"/> is not a token.
    /// </exception>
    public static PlacementFrame Ledger(string federation, string stableCaller, string interactionKind, string idempotencyToken) =>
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
    /// <returns>A placement-key frame.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public static PlacementFrame Placement(PlacementKey key)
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
    /// <returns>An exact identity frame.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> is <see langword="null"/>.</exception>
    public static PlacementFrame Exact(QualifiedIdentity identity)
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
    /// identity chain, or from <see cref="Ledger"/> for a ledger or claim-facts chain. A subject is always a frame, never bytes or
    /// text.
    /// </param>
    /// <returns>A chain frame.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="subject"/> is not the frame kind that <paramref name="kind"/> requires.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not defined.</exception>
    public static PlacementFrame Chain(EvidenceChainKind kind, PlacementFrame subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        (byte[] stream, byte[] chainKind, PlacementFrameKind subjectKind) = kind switch
        {
            EvidenceChainKind.Assignment => ("placement"u8.ToArray(), "assignment"u8.ToArray(), PlacementFrameKind.PlacementKey),
            EvidenceChainKind.Identity => ("placement"u8.ToArray(), "identity"u8.ToArray(), PlacementFrameKind.ExactIdentity),
            EvidenceChainKind.Ledger => ("ledger"u8.ToArray(), "ledger"u8.ToArray(), PlacementFrameKind.Ledger),
            EvidenceChainKind.ClaimFacts => ("ledger"u8.ToArray(), "claimFacts"u8.ToArray(), PlacementFrameKind.Ledger),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        return subject.Kind == subjectKind
            ? new(PlacementFrameKind.Chain, PlacementFraming.Frame(stream, chainKind, subject.Bytes.ToArray()))
            : throw new ArgumentException($"A {kind} chain needs a {subjectKind} subject frame, not {subject.Kind}.", nameof(subject));
    }

    /// <inheritdoc/>
    public bool Equals(PlacementFrame? other) =>
        other is not null && Kind == other.Kind && _bytes.AsSpan().SequenceEqual(other._bytes);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as PlacementFrame);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = default(HashCode);
        hash.Add(Kind);
        hash.AddBytes(_bytes);
        return hash.ToHashCode();
    }

    /// <summary>Returns a redacted description that reveals only the kind.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"PlacementFrame {{ Kind = {Kind} }}";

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
