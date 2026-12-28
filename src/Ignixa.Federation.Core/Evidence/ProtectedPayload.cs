using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>
/// The sealed body of a ledger <see cref="EvidenceTransitions.ClaimFacts"/> record: ciphertext from
/// <see cref="IReplayFactProtector.Seal"/> and the key version it was sealed under. It is the single exception to the
/// rule that evidence carries no bodies, and it never holds plaintext.
/// </summary>
/// <remarks>
/// <para>
/// The only public way to make one is <see cref="Seal"/>, which encrypts through the protector; there is no public
/// constructor over bare bytes, so a caller cannot wrap plaintext and call it sealed. Reading a stored record goes
/// through an internal decoder that accepts only the canonical stored text (see <see cref="EvidenceFormat"/>); the
/// record's content hash proves the bytes are the ones hashed, not that they are canonical, so the decoder checks that
/// itself. Instances are immutable and own a private copy of the ciphertext.
/// </para>
/// <para>
/// The stored value is a list of segments (addendum 11, T1), each sealed under one key: a scope, a key id, the key
/// version and the ciphertext. The scope is <see cref="ServiceScope"/> (the federation's replay-fact key) or the
/// reserved <c>subject</c> (a per-subject key, so erasing one subject's key shreds only that segment). Segments are in
/// strictly increasing ordinal order of scope, then key id, and each segment's associated data is the record's binding
/// followed by the segment's own frame: scope, key id, key version, index and count. This build writes and reads one
/// profile only, a single service segment with the key id <see cref="ServiceKeyId"/>; a stored payload with any other
/// well-formed segment list is refused as unsupported, never skipped, because no subject plaintext layout is specified.
/// </para>
/// <para>
/// The plaintext is at most <see cref="MaxPlaintextBytes"/> in total across segments, checked before sealing. The
/// ciphertext is at most <see cref="MaxCiphertextBytes"/>, checked on the protector's output and on read, before the
/// stored text is decoded.
/// </para>
/// <para>
/// <see cref="ToString"/>, the debugger display and every exception message name only the key version and the length;
/// none carries plaintext or ciphertext. A protector failure in <see cref="Seal"/> or <see cref="Open"/> surfaces as a
/// <see cref="CryptographicException"/> with a fixed message and no inner exception, because the protector's own
/// exception can quote plaintext or associated data; only <see cref="OperationCanceledException"/> passes unchanged.
/// </para>
/// </remarks>
[DebuggerDisplay("{ToString(),nq}")]
public sealed class ProtectedPayload : IEquatable<ProtectedPayload>
{
    /// <summary>The largest plaintext that may be sealed, in bytes (1 MiB).</summary>
    public const int MaxPlaintextBytes = 1_048_576;

    /// <summary>
    /// The most <see cref="IReplayFactProtector.Seal"/> may add to the plaintext, in bytes: nonce, tag and any
    /// algorithm or key-version header. AES-256-GCM adds 28.
    /// </summary>
    /// <remarks>
    /// A crypto-shredding erasure decision with a per-record wrapped key may need more overhead than this. Under Astra
    /// Addendum 13 an erasure profile must fit v1's bounds or come in a later format version, and the bound changes only
    /// by an explicit design ruling.
    /// </remarks>
    public const int MaxSealOverheadBytes = 256;

    /// <summary>The largest ciphertext accepted on write or read, in bytes.</summary>
    public const int MaxCiphertextBytes = MaxPlaintextBytes + MaxSealOverheadBytes;

    /// <summary>The length of the canonical base64 text of a <see cref="MaxCiphertextBytes"/> ciphertext.</summary>
    internal const int MaxEncodedCiphertextLength = (MaxCiphertextBytes + 2) / 3 * 4;

    /// <summary>The most digits a positive key version has: those of <see cref="int.MaxValue"/>.</summary>
    internal const int MaxKeyVersionDigits = 10;

    /// <summary>The scope of the segment sealed under the federation's replay-fact key.</summary>
    public const string ServiceScope = "service";

    /// <summary>The key id of the service segment: the replay-fact protector is one key, versioned by key version.</summary>
    public const string ServiceKeyId = "service";

    /// <summary>
    /// The scope reserved for a segment sealed under a per-subject key. It is well formed but unsupported: no subject
    /// plaintext layout is specified yet.
    /// </summary>
    internal const string SubjectScope = "subject";

    /// <summary>The longest key id, in UTF-8 bytes; bounded before it is compared.</summary>
    internal const int MaxKeyIdLength = 256;

    /// <summary>The one message of every stored-payload read failure.</summary>
    internal const string MalformedMessage = "The stored protected payload is malformed or out of bounds.";

    /// <summary>
    /// The message of a well-formed stored payload whose segments are not the one profile this build reads: a subject
    /// segment, another key id or a second segment. It fails the record closed.
    /// </summary>
    internal const string UnsupportedMessage = "The stored protected payload uses a segment profile this build does not support.";

    /// <summary>The one message of every protector failure while sealing.</summary>
    internal const string SealFailedMessage = "The replay fact protector could not seal the protected payload.";

    /// <summary>
    /// The one message of every protector failure while opening. The protector's contract reports a missing key and a
    /// failed authentication with the same exception type, so the message names both.
    /// </summary>
    internal const string OpenFailedMessage =
        "The protected payload could not be opened: its key version has no key, or it does not authenticate.";

    private readonly byte[] ciphertext;

    private ProtectedPayload(int keyVersion, byte[] ciphertext)
    {
        KeyVersion = keyVersion;
        this.ciphertext = ciphertext;
    }

    /// <summary>Gets the positive key version the payload was sealed under.</summary>
    public int KeyVersion { get; }

    /// <summary>Gets a read-only view of the stored ciphertext.</summary>
    /// <remarks>
    /// A span, not a <see cref="ReadOnlyMemory{T}"/>: a memory over the private array would hand that array back
    /// through <c>MemoryMarshal.TryGetArray</c>. The span is a read-only view, not isolation: an unsafe-by-convention
    /// API such as <c>MemoryMarshal.GetReference</c>, callable without an <c>unsafe</c> context, can still reach and
    /// mutate the bytes, which would change the payload's hash and equality. A caller that needs an isolated copy takes
    /// one with <c>ToArray()</c>.
    /// </remarks>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public ReadOnlySpan<byte> Ciphertext => ciphertext;

    /// <summary>Gets the ciphertext length in bytes.</summary>
    public int Length => ciphertext.Length;

    /// <summary>
    /// Seals <paramref name="plaintext"/> through <paramref name="protector"/> under <paramref name="keyVersion"/> as the
    /// payload's one service segment.
    /// </summary>
    /// <param name="protector">The replay fact protector; the only source of ciphertext.</param>
    /// <param name="keyVersion">The positive key version to seal under, normally the protector's current version.</param>
    /// <param name="plaintext">The encoded claim facts, at most <see cref="MaxPlaintextBytes"/>; never stored.</param>
    /// <param name="recordBinding">
    /// The record's binding, which the segment's frame follows in the associated data; not stored. It must itself be a
    /// placement frame (or otherwise self-delimiting) for the concatenation to be unambiguous.
    /// </param>
    /// <returns>The sealed payload, owning a copy of the protector's output.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="protector"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="keyVersion"/> is not positive.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="plaintext"/> exceeds <see cref="MaxPlaintextBytes"/>; the protector is not called.
    /// </exception>
    /// <exception cref="CryptographicException">
    /// The protector failed (any exception but cancellation, surfaced with one fixed message and no inner exception),
    /// or returned an empty result or one more than <see cref="MaxSealOverheadBytes"/> longer than the plaintext (and
    /// so possibly longer than <see cref="MaxCiphertextBytes"/>).
    /// </exception>
    /// <exception cref="OperationCanceledException">The protector was cancelled; propagated unchanged.</exception>
    public static ProtectedPayload Seal(
        IReplayFactProtector protector,
        int keyVersion,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> recordBinding)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keyVersion);
        if (plaintext.Length > MaxPlaintextBytes)
        {
            throw new ArgumentException($"The plaintext must be at most {MaxPlaintextBytes} bytes.", nameof(plaintext));
        }

        byte[]? sealedBytes;
        try
        {
            sealedBytes = protector.Seal(keyVersion, plaintext, [.. recordBinding, .. ServiceSegmentBinding(keyVersion)]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The protector's message or inner exception can quote the plaintext or associated data; neither leaves here.
            throw new CryptographicException(SealFailedMessage);
        }

        // The plaintext is within MaxPlaintextBytes, so the relative bound also keeps the output within
        // MaxCiphertextBytes.
        if (sealedBytes is null || sealedBytes.Length == 0 || sealedBytes.Length - plaintext.Length > MaxSealOverheadBytes)
        {
            throw new CryptographicException(
                $"The protector must return a non-empty ciphertext at most {MaxSealOverheadBytes} bytes longer than the plaintext.");
        }

        // The protector may keep its array; the payload owns its own copy.
        return new ProtectedPayload(keyVersion, sealedBytes.AsSpan().ToArray());
    }

    /// <summary>
    /// Decides whether the payload of an existing <see cref="EvidenceTransitions.ClaimFacts"/> blob permits adoption
    /// after a create-only conflict; the caller still checks every other field. Nothing is decrypted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In addition to every condition of the general adoption rule (see <see cref="IEvidenceWriter"/>), the payload
    /// adopts only when the stored payload equals the candidate (<see cref="Equals(ProtectedPayload)"/>: the same
    /// segments, key version and byte-identical ciphertext) and the SHA-256 of the stored payload's canonical text
    /// (lowercase hex, see <see cref="ComputePayloadHash"/>) equals <paramref name="claimFactsHash"/>. Differing
    /// ciphertexts never adopt, whatever they decrypt to. The hash covers every segment's scope, key id and key version
    /// as well as its ciphertext, so equality and the hash refuse a relabelled payload independently.
    /// </para>
    /// <para>
    /// <paramref name="claimFactsHash"/> is the expected hash. The writer passes the candidate's frozen payload's
    /// <see cref="ComputePayloadHash"/>: the payload is sealed once, before the freeze, and every retry within the
    /// attempt writes those frozen bytes, so that hash equals the frozen <see cref="EvidenceTransitions.Claimed"/>
    /// draft's <c>claimFactsHash</c>, which the placement unit checks before the first append. It is never recomputed
    /// from the stored blob, which would make the check vacuous, and never read from a stored <c>Claimed</c> record.
    /// With the write rule, the durable <c>ClaimFacts</c> payload, created or adopted, always hashes to the frozen
    /// <c>Claimed</c> draft's <c>claimFactsHash</c>.
    /// </para>
    /// <para>
    /// A resealed candidate therefore never adopts a frozen blob, and a stored blob from a resealed draft never adopts.
    /// A resealed candidate that is created would break the binding to <see cref="EvidenceTransitions.Claimed"/>, which
    /// is why resealing within an attempt is forbidden; replay refuses that mismatch.
    /// </para>
    /// <para>
    /// Adoption opens neither payload. Once the two are byte-identical under one key version, opening them would only
    /// show whether that key version still opens, and the candidate was sealed under it in this attempt. This relies on
    /// the claim-facts associated data binding only fields the general adoption rule requires to be identical, never
    /// <see cref="EvidenceRecord.Utc"/> or raw fact strings, so the stored payload opens under the adopted record's
    /// associated data exactly as the candidate would under its own; #118 must keep it so. Whether a
    /// durable payload opens is decided at replay, where a payload that does not open is unavailable, never absent. On
    /// adoption the caller keeps the stored blob's bytes and its receipt; it never re-encrypts or rewrites them, and the
    /// candidate is discarded.
    /// </para>
    /// </remarks>
    /// <param name="stored">The payload read back from the existing blob.</param>
    /// <param name="candidate">
    /// The payload of the record this attempt failed to create: normally the frozen payload, sealed once before the
    /// freeze.
    /// </param>
    /// <param name="claimFactsHash">
    /// The expected hash: the writer passes the candidate's frozen payload's <see cref="ComputePayloadHash"/>, which
    /// equals the frozen <c>Claimed</c> draft's <c>claimFactsHash</c>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the payload permits adoption; <see langword="false"/> to refuse the conflict,
    /// because the stored payload is not byte-identical to the candidate or its ciphertext does not match
    /// <paramref name="claimFactsHash"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">A payload or the hash is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="claimFactsHash"/> is not 64 lowercase hex characters.</exception>
    public static bool CanAdoptClaimFacts(ProtectedPayload stored, ProtectedPayload candidate, string claimFactsHash)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(candidate);
        EvidenceGuard.Sha256Hex(claimFactsHash, nameof(claimFactsHash));
        return stored.Equals(candidate)
            && string.Equals(stored.ComputePayloadHash(), claimFactsHash, StringComparison.Ordinal);
    }

    /// <summary>Authenticates and decrypts the payload's service segment.</summary>
    /// <param name="protector">The replay fact protector.</param>
    /// <param name="recordBinding">The record binding the payload was sealed with; the segment's frame is appended.</param>
    /// <returns>The plaintext, owned by the caller, who should clear it when done.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="protector"/> is null.</exception>
    /// <exception cref="CryptographicException">
    /// The protector failed: the key version has no key, or the payload does not authenticate. The protector's contract
    /// does not tell these apart, so the exception carries one fixed message and no inner exception.
    /// </exception>
    /// <exception cref="OperationCanceledException">The protector was cancelled; propagated unchanged.</exception>
    public byte[] Open(IReplayFactProtector protector, ReadOnlySpan<byte> recordBinding)
    {
        ArgumentNullException.ThrowIfNull(protector);
        try
        {
            return protector.Open(KeyVersion, ciphertext, [.. recordBinding, .. ServiceSegmentBinding(KeyVersion)]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // As in Seal: the protector's message or inner exception can quote the associated data.
            throw new CryptographicException(OpenFailedMessage);
        }
    }

    /// <summary>
    /// Computes the SHA-256 of the whole canonical payload, the segment array's canonical stored text
    /// (<see cref="WriteTo"/>), as 64 lowercase hex characters: the <c>claimFactsHash</c> a
    /// <see cref="EvidenceTransitions.Claimed"/> record carries for this payload. It hashes the segments, not the
    /// ciphertext alone, so it covers every segment's scope, key id, key version and ciphertext (addendum 11, T1).
    /// </summary>
    /// <returns>The lowercase hex digest.</returns>
    public string ComputePayloadHash() => Convert.ToHexStringLower(SHA256.HashData(CanonicalBytes()));

    /// <summary>
    /// Writes the canonical <c>protectedPayload</c> value: an array of one segment,
    /// <c>[{"scope":"service","keyId":"service","keyVersion":n,"ciphertext":"base64"}]</c>, members in that order, the
    /// ciphertext as padded standard base64 with no escapes.
    /// </summary>
    /// <remarks>
    /// The value is built as its exact canonical bytes and written raw, so the writer's encoder cannot escape a name or
    /// a base64 character. An indented writer would still put whitespace around the value, which <see cref="ReadFrom"/>
    /// refuses, so it is refused before anything is written. The record encoder writes the member name; see
    /// <see cref="EvidenceFormat"/>.
    /// </remarks>
    /// <param name="writer">The writer of the record's canonical body.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="writer"/> indents; nothing has been written.</exception>
    public void WriteTo(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (writer.Options.Indented)
        {
            throw new ArgumentException("The protected payload must be written with a non-indented writer.", nameof(writer));
        }

        writer.WriteRawValue(CanonicalBytes(), skipInputValidation: false);
    }

    /// <summary>
    /// Reads a stored <c>protectedPayload</c> value written by <see cref="WriteTo"/>. The reader is positioned on the
    /// value's start token and is left on its end token.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the only path that builds a payload from bytes. It enforces the canonical text of the value: a non-empty
    /// array of segments, each exactly the four members in canonical order with unescaped names, a known unescaped scope,
    /// an unescaped key id of 1 to <see cref="MaxKeyIdLength"/> bytes, a positive integer key version, unescaped
    /// canonical base64 whose encoded length is checked before it is decoded, and nothing between tokens but the
    /// required punctuation. Segments are in strictly increasing ordinal order of scope then key id, so a duplicate is
    /// malformed. Whitespace, or a comment the caller's reader skips, moves a token from its canonical position and is
    /// refused. The record's content hash cannot give this guarantee: it proves the stored bytes are the bytes that were
    /// hashed, not that they are canonical. The record reader owns the same obligation for the rest of the record: it
    /// compares the raw stored bytes with their canonical re-encoding before accepting them. This method does not
    /// authenticate; <see cref="Open"/> authenticates the ciphertext.
    /// </para>
    /// <para>
    /// A well-formed segment that is not the one supported profile (the first segment is not the service segment with
    /// key id <see cref="ServiceKeyId"/>, or a second segment follows it) is refused with <see cref="UnsupportedMessage"/>
    /// as soon as its scope and key id are read, before its ciphertext is decoded; at most one ciphertext is ever
    /// decoded. Every other failure, including malformed JSON the reader itself rejects, carries
    /// <see cref="MalformedMessage"/>. Both are an <see cref="InvalidDataException"/> with no inner exception, so no
    /// stored byte or position leaks.
    /// </para>
    /// </remarks>
    /// <param name="reader">The reader over the stored record.</param>
    /// <returns>The rehydrated payload.</returns>
    /// <exception cref="InvalidDataException">The value is not a well-formed, in-bounds, supported stored payload.</exception>
    internal static ProtectedPayload ReadFrom(ref Utf8JsonReader reader)
    {
        try
        {
            // Each token must start exactly where the canonical text puts it, so the only bytes between tokens are the
            // required punctuation: whitespace, or a comment the caller's reader skips, moves a token and is refused.
            Expect(reader.TokenType == JsonTokenType.StartArray);
            long next = reader.TokenStartIndex + 1;

            Expect(reader.Read() && reader.TokenType == JsonTokenType.StartObject && reader.TokenStartIndex == next);
            next++;
            (byte[] scope, byte[] keyId) = ReadSegmentKey(ref reader, ref next);
            if (!scope.AsSpan().SequenceEqual("service"u8) || !keyId.AsSpan().SequenceEqual("service"u8))
            {
                throw Unsupported();
            }

            ExpectProperty(ref reader, "keyVersion"u8, next);
            next += QuotedNameAndColon("keyVersion"u8);

            // JSON's number grammar has no plus sign or leading zero, the > 0 check refuses a minus sign, and
            // TryGetInt32 refuses a fraction or exponent, so a positive key version read here has exactly one text: its
            // digits. The token's length is bounded first: parsing a token split across segments copies it.
            Expect(reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TokenStartIndex == next);
            long keyVersionLength = ValueLength(ref reader);
            Expect(keyVersionLength <= MaxKeyVersionDigits);
            Expect(reader.TryGetInt32(out int keyVersion) && keyVersion > 0);
            next += keyVersionLength + 1;

            ExpectProperty(ref reader, "ciphertext"u8, next);
            next += QuotedNameAndColon("ciphertext"u8);

            // An escaped value is refused too: its raw text holds '\', which is not in the base64 alphabet.
            Expect(reader.Read() && reader.TokenType == JsonTokenType.String && reader.TokenStartIndex == next);
            long encodedLength = ValueLength(ref reader);
            Expect(encodedLength is > 0 and <= MaxEncodedCiphertextLength);
            byte[] ciphertext = DecodeCanonical(
                reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan);
            next += encodedLength + 2;

            Expect(reader.Read() && reader.TokenType == JsonTokenType.EndObject && reader.TokenStartIndex == next);
            next++;

            Expect(reader.Read());
            if (reader.TokenType == JsonTokenType.EndArray && reader.TokenStartIndex == next)
            {
                return new ProtectedPayload(keyVersion, ciphertext);
            }

            // A second segment is read only as far as its scope and key id: well formed and in order, it is unsupported.
            Expect(reader.TokenType == JsonTokenType.StartObject && reader.TokenStartIndex == next + 1);
            next += 2;
            (byte[] secondScope, byte[] secondKeyId) = ReadSegmentKey(ref reader, ref next);
            int order = secondScope.AsSpan().SequenceCompareTo(scope);
            Expect(order > 0 || (order == 0 && secondKeyId.AsSpan().SequenceCompareTo(keyId) > 0));
            throw Unsupported();
        }
        catch (JsonException)
        {
            // The reader's message names a stored byte and its position; neither leaves this method.
            throw Malformed();
        }
    }

    /// <summary>
    /// Determines whether another payload has the same segments: here, the one service segment with the same key version
    /// and byte-identical ciphertext. Two seals of the same plaintext are not equal, and adoption requires equality; see
    /// <see cref="CanAdoptClaimFacts"/>.
    /// </summary>
    /// <param name="other">The payload to compare.</param>
    /// <returns><see langword="true"/> when the key version and ciphertext bytes are equal.</returns>
    public bool Equals(ProtectedPayload? other) =>
        other is not null && KeyVersion == other.KeyVersion && ciphertext.AsSpan().SequenceEqual(other.ciphertext);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as ProtectedPayload);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(KeyVersion);
        hash.AddBytes(ciphertext);
        return hash.ToHashCode();
    }

    /// <summary>Returns a redacted description with the key version and length only.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() =>
        $"ProtectedPayload {{ KeyVersion = {KeyVersion}, Length = {ciphertext.Length}, Ciphertext = <redacted> }}";

    /// <summary>The canonical bytes of the value, as <see cref="WriteTo"/> writes them and <see cref="ReadFrom"/> accepts.</summary>
    internal byte[] CanonicalBytes()
    {
        ReadOnlySpan<byte> start = "[{\"scope\":\"service\",\"keyId\":\"service\",\"keyVersion\":"u8;
        ReadOnlySpan<byte> middle = ",\"ciphertext\":\""u8;
        ReadOnlySpan<byte> end = "\"}]"u8;
        Span<byte> digits = stackalloc byte[MaxKeyVersionDigits];
        bool formatted = Utf8Formatter.TryFormat(KeyVersion, digits, out int digitCount);
        Debug.Assert(formatted, "A positive int has at most MaxKeyVersionDigits digits.");
        int encodedLength = Base64.GetMaxEncodedToUtf8Length(ciphertext.Length);

        byte[] bytes = new byte[start.Length + digitCount + middle.Length + encodedLength + end.Length];
        Span<byte> rest = bytes;
        start.CopyTo(rest);
        rest = rest[start.Length..];
        digits[..digitCount].CopyTo(rest);
        rest = rest[digitCount..];
        middle.CopyTo(rest);
        rest = rest[middle.Length..];
        Base64.EncodeToUtf8(ciphertext, rest, out _, out int written);
        end.CopyTo(rest[written..]);
        return bytes;
    }

    /// <summary>
    /// The frame the service segment appends to the record binding in its associated data: scope, key id, key version,
    /// index 0 and count 1. The SQL copy of the replay facts carries the same frame, so both seals of a claim describe
    /// their key the same way.
    /// </summary>
    internal static byte[] ServiceSegmentBinding(int keyVersion) =>
        PlacementFraming.Frame("service"u8.ToArray(), "service"u8.ToArray(), BigEndian((uint)keyVersion), BigEndian(0), BigEndian(1));

    // Reads a segment's scope and key id; the reader is on the segment's start token and next is one past it. Leaves
    // next where the key version's name starts.
    private static (byte[] Scope, byte[] KeyId) ReadSegmentKey(ref Utf8JsonReader reader, ref long next)
    {
        ExpectProperty(ref reader, "scope"u8, next);
        next += QuotedNameAndColon("scope"u8);
        Expect(reader.Read() && reader.TokenType == JsonTokenType.String && reader.TokenStartIndex == next && !reader.ValueIsEscaped);
        long scopeLength = ValueLength(ref reader);
        Expect(scopeLength == ServiceScope.Length && (reader.ValueTextEquals("service"u8) || reader.ValueTextEquals("subject"u8)));
        byte[] scope = reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan.ToArray();
        next += scopeLength + 3;

        ExpectProperty(ref reader, "keyId"u8, next);
        next += QuotedNameAndColon("keyId"u8);
        Expect(reader.Read() && reader.TokenType == JsonTokenType.String && reader.TokenStartIndex == next && !reader.ValueIsEscaped);
        long keyIdLength = ValueLength(ref reader);
        Expect(keyIdLength is > 0 and <= MaxKeyIdLength);
        byte[] keyId = reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan.ToArray();
        next += keyIdLength + 3;
        return (scope, keyId);
    }

    private static byte[] BigEndian(uint value)
    {
        byte[] bytes = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] DecodeCanonical(ReadOnlySpan<byte> encoded)
    {
        // Bounded by the length check above: at most MaxCiphertextBytes + 2 bytes.
        byte[] buffer = new byte[Base64.GetMaxDecodedFromUtf8Length(encoded.Length)];
        OperationStatus status = Base64.DecodeFromUtf8(encoded, buffer, out int consumed, out int written);
        Expect(status == OperationStatus.Done && consumed == encoded.Length);
        Expect(written is > 0 and <= MaxCiphertextBytes);

        // Decoding tolerates forms the encoder never writes (whitespace, nonzero pad bits); only the canonical text
        // is accepted, so one payload has one stored form and one content hash.
        Span<byte> reencoded = new byte[Base64.GetMaxEncodedToUtf8Length(written)];
        Base64.EncodeToUtf8(buffer.AsSpan(0, written), reencoded, out _, out int reencodedLength);
        Expect(reencoded[..reencodedLength].SequenceEqual(encoded));
        return buffer.AsSpan(0, written).ToArray();
    }

    // The property name token starts at its opening quote; the value starts after the closing quote and the colon.
    private static void ExpectProperty(ref Utf8JsonReader reader, ReadOnlySpan<byte> name, long start) =>
        Expect(reader.Read()
            && reader.TokenType == JsonTokenType.PropertyName
            && reader.TokenStartIndex == start
            && !reader.ValueIsEscaped
            && reader.ValueTextEquals(name));

    private static int QuotedNameAndColon(ReadOnlySpan<byte> name) => name.Length + 3;

    // The raw length of the current token's value: for a string, without its quotes.
    private static long ValueLength(ref Utf8JsonReader reader) =>
        reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;

    private static void Expect(bool condition)
    {
        if (!condition)
        {
            throw Malformed();
        }
    }

    private static InvalidDataException Malformed() => new(MalformedMessage);

    private static InvalidDataException Unsupported() => new(UnsupportedMessage);
}
