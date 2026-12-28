using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// A ledger record's replay facts: what the ledger must read back and recovery must rebuild from, which is stored only
/// sealed (<see cref="Seal"/>). Format v1 carries the admission facts of a <c>Claimed</c> record; the facts of later
/// transitions (permit commitment, send deadline, outcome, receipt) arrive with those transitions in a later format
/// version.
/// </summary>
/// <remarks>
/// <para>
/// The facts carry the stable caller, the interaction kind and the idempotency token, so recovery can rebuild the ledger
/// frame without the raw <c>Idempotency-Key</c> header and recompute L (<see cref="LedgerRecord.Restore"/>). The
/// federation is never a fact: it comes from trusted configuration. The facts never hold a resource body, a raw
/// idempotency key, a credential or a permit nonce.
/// </para>
/// <para>
/// The encoding is the placement framing (each field a big-endian <c>uint32</c> byte count, then its bytes): the magic
/// <c>ILRF</c>, the format version byte, stable caller and interaction kind (strict UTF-8), the token, fingerprint,
/// caller scope hash, grant digest and claim-facts hash (64 ASCII lowercase hex each), the admission ID (16 bytes, network order), the
/// identity count (<c>uint32</c>), then each identity's shard alias, type and id, in ordinal order. Decoding is strict:
/// any other shape is refused.
/// </para>
/// <para>
/// The image a claim's protected facts embed (#152) is the same encoding under the magic <c>ILRI</c> without the
/// claim-facts hash, so a rebuild with no SQL restores these facts from the evidence and adds the hash it recomputes. The
/// magic and version byte are the plaintext's version discriminator, separate from the evidence envelope's format
/// version.
/// </para>
/// <para>Immutable and thread-safe. <see cref="ToString"/> reveals no fact.</para>
/// </remarks>
public sealed class LedgerReplayFacts
{
    /// <summary>The most exact identities one record may carry.</summary>
    public const int MaxIdentities = 1000;

    /// <summary>The longest stable caller and interaction kind, in UTF-8 bytes.</summary>
    public const int MaxTextBytes = 1024;

    private const byte FormatVersion = 1;
    private const int FieldsBeforeIdentities = 11;

    // Every failure of the protector itself: its exception may quote what it was given, so none of it leaves.
    private const string ProtectorFailed = "The replay fact protector failed.";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Magic = "ILRF"u8.ToArray();
    private static readonly byte[] ImageMagic = "ILRI"u8.ToArray();
    private static readonly byte[] AssociatedDomain = "Ignixa.Federation/replayFacts/v1"u8.ToArray();

    /// <param name="stableCaller">The nonempty stable caller identity, as in the ledger frame.</param>
    /// <param name="interactionKind">The nonempty interaction kind, as in the ledger frame.</param>
    /// <param name="idempotencyToken">The token from <see cref="IPlacementKeyProtector.ProtectIdempotencyKey"/>, never the raw header.</param>
    /// <param name="fingerprint">The keyed fingerprint of the original canonical request.</param>
    /// <param name="callerScopeHash">The keyed caller scope digest.</param>
    /// <param name="grantDigest">The keyed digest of the effective grant.</param>
    /// <param name="admissionId">The fresh admission ID.</param>
    /// <param name="identities">The exact identities the admission froze, 1 to <see cref="MaxIdentities"/>, all distinct.</param>
    /// <param name="claimFactsHash">
    /// The SHA-256 of the sealed claim facts' canonical stored payload (#118, addendum 11 T1), 64 lowercase hex
    /// characters; absent (null) in the facts an
    /// admission builds, and set by the store with <see cref="WithClaimFactsHash"/> once it has sealed the claim facts.
    /// Required to seal; always present in sealed facts.
    /// </param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A fact is empty, too long, not valid UTF-8 or not 64 lowercase hex characters, or the identities are empty, too many or repeated.</exception>
    public LedgerReplayFacts(
        string stableCaller,
        string interactionKind,
        string idempotencyToken,
        string fingerprint,
        string callerScopeHash,
        string grantDigest,
        Guid admissionId,
        IReadOnlyCollection<QualifiedIdentity> identities,
        string? claimFactsHash = null)
    {
        ArgumentNullException.ThrowIfNull(identities);
        StableCaller = Text(stableCaller, nameof(stableCaller));
        InteractionKind = Text(interactionKind, nameof(interactionKind));
        IdempotencyToken = EvidenceGuard.Sha256Hex(idempotencyToken, nameof(idempotencyToken));
        Fingerprint = EvidenceGuard.Sha256Hex(fingerprint, nameof(fingerprint));
        CallerScopeHash = EvidenceGuard.Sha256Hex(callerScopeHash, nameof(callerScopeHash));
        GrantDigest = EvidenceGuard.Sha256Hex(grantDigest, nameof(grantDigest));
        AdmissionId = EvidenceGuard.Nonempty(admissionId, nameof(admissionId));
        ClaimFactsHash = claimFactsHash is null ? null : EvidenceGuard.Sha256Hex(claimFactsHash, nameof(claimFactsHash));
        if (identities.Any(identity => identity is null))
        {
            throw new ArgumentException("An identity is null.", nameof(identities));
        }

        Identities = identities.ToFrozenSet();
        if (Identities.Count == 0 || Identities.Count != identities.Count || Identities.Count > MaxIdentities)
        {
            throw new ArgumentException($"Expected 1 to {MaxIdentities} distinct exact identities.", nameof(identities));
        }
    }

    /// <summary>Gets the stable caller identity.</summary>
    public string StableCaller { get; }

    /// <summary>Gets the interaction kind.</summary>
    public string InteractionKind { get; }

    /// <summary>Gets the idempotency token.</summary>
    public string IdempotencyToken { get; }

    /// <summary>Gets the keyed request fingerprint.</summary>
    public string Fingerprint { get; }

    /// <summary>Gets the keyed caller scope digest.</summary>
    public string CallerScopeHash { get; }

    /// <summary>Gets the keyed grant digest.</summary>
    public string GrantDigest { get; }

    /// <summary>Gets the admission ID.</summary>
    public Guid AdmissionId { get; }

    /// <summary>Gets the exact identities the admission froze.</summary>
    public FrozenSet<QualifiedIdentity> Identities { get; }

    /// <summary>
    /// Gets the SHA-256 of the sealed claim facts' canonical stored payload as 64 lowercase hex characters, or null before
    /// the store has sealed them. Replay requires the <c>Claimed</c> record's <c>claimFactsHash</c> to equal it.
    /// </summary>
    public string? ClaimFactsHash { get; }

    /// <summary>Returns these facts with the hash of the claim facts the store has just sealed.</summary>
    /// <param name="claimFactsHash">The SHA-256 of the claim-facts payload's canonical text, 64 lowercase hex characters.</param>
    /// <returns>The facts, ready to seal.</returns>
    /// <exception cref="ArgumentException"><paramref name="claimFactsHash"/> is not 64 lowercase hex characters.</exception>
    /// <exception cref="InvalidOperationException">The facts already carry a claim-facts hash.</exception>
    public LedgerReplayFacts WithClaimFactsHash(string claimFactsHash)
    {
        EvidenceGuard.Sha256Hex(claimFactsHash, nameof(claimFactsHash));
        return ClaimFactsHash is null
            ? new LedgerReplayFacts(StableCaller, InteractionKind, IdempotencyToken, Fingerprint, CallerScopeHash, GrantDigest, AdmissionId, Identities, claimFactsHash)
            : throw new InvalidOperationException("The replay facts already carry a claim-facts hash.");
    }

    /// <summary>Opens sealed facts for the ledger key L.</summary>
    /// <param name="protector">The replay fact protector.</param>
    /// <param name="ledgerKey">The ledger key L the facts were sealed for.</param>
    /// <param name="target">The stored pinned target the facts were sealed with.</param>
    /// <param name="envelope">The stored envelope.</param>
    /// <returns>The facts.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="ledgerKey"/> is not 64 lowercase hex characters.</exception>
    /// <exception cref="CryptographicException">
    /// The facts do not authenticate for this L and key version, or the protector failed; the message is fixed and carries no
    /// inner exception.
    /// </exception>
    /// <exception cref="InvalidDataException">The facts authenticate but are not a valid encoding.</exception>
    public static LedgerReplayFacts Open(IReplayFactProtector protector, string ledgerKey, Target target, ReplayFactsEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(envelope);
        byte[] associatedData = AssociatedData(ledgerKey, target, envelope.KeyVersion);
        byte[] plaintext;
        try
        {
            plaintext = protector.Open(envelope.KeyVersion, envelope.Ciphertext.Span, associatedData);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            throw new CryptographicException(ProtectorFailed);
        }

        try
        {
            return Decode(plaintext);
        }
        finally
        {
            // Clears the opened buffer only. The decoded values (strings, identities) are managed copies the caller holds,
            // and are not cleared.
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Seals these facts for the ledger key L under the protector's current key version.</summary>
    /// <param name="protector">The replay fact protector.</param>
    /// <param name="ledgerKey">The ledger key L the facts belong to; bound as associated data.</param>
    /// <param name="target">The admission's pinned target, stored in plain columns; bound as associated data.</param>
    /// <returns>The envelope to store.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="protector"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="ledgerKey"/> is not 64 lowercase hex characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The protector's current key version is not positive.</exception>
    /// <exception cref="InvalidOperationException">The facts carry no claim-facts hash yet (<see cref="WithClaimFactsHash"/>).</exception>
    /// <exception cref="CryptographicException">The protector failed; the message is fixed and carries no inner exception.</exception>
    public ReplayFactsEnvelope Seal(IReplayFactProtector protector, string ledgerKey, Target target)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(target);
        int version = protector.CurrentKeyVersion;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version, nameof(protector));
        byte[] encoded = Encode();
        try
        {
            byte[] associatedData = AssociatedData(ledgerKey, target, version);
            byte[] sealedFacts;
            try
            {
                sealedFacts = protector.Seal(version, encoded, associatedData);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                throw new CryptographicException(ProtectorFailed);
            }

            return new ReplayFactsEnvelope(version, sealedFacts);
        }
        finally
        {
            // Clears the final encoded buffer only. The per-field arrays Encode built it from, and the facts' own values,
            // are not cleared.
            CryptographicOperations.ZeroMemory(encoded);
        }
    }

    /// <summary>Returns a redacted description that reveals no fact.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"LedgerReplayFacts {{ Identities = {Identities.Count}, <redacted> }}";

    /// <summary>
    /// Returns whether these facts are the image of the given sealed facts (#152): equal in every field but the claim-facts
    /// hash, the one excluded field, which these facts must not carry and the sealed facts must.
    /// </summary>
    /// <param name="sealedFacts">The facts the store sealed, carrying the claim-facts hash.</param>
    /// <returns><see langword="true"/> when the two encode byte-equal once these facts take the sealed facts' hash.</returns>
    public bool IsImageOf(LedgerReplayFacts sealedFacts)
    {
        ArgumentNullException.ThrowIfNull(sealedFacts);
        if (ClaimFactsHash is not null || sealedFacts.ClaimFactsHash is not { } hash)
        {
            return false;
        }

        byte[] expected = sealedFacts.Encode();
        byte[] actual = WithClaimFactsHash(hash).Encode();
        try
        {
            return actual.AsSpan().SequenceEqual(expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expected);
            CryptographicOperations.ZeroMemory(actual);
        }
    }

    /// <summary>Encodes the facts in format v1.</summary>
    /// <exception cref="InvalidOperationException">The facts carry no claim-facts hash yet.</exception>
    internal byte[] Encode() =>
        EncodeAs(Magic, ClaimFactsHash ?? throw new InvalidOperationException("Replay facts are sealed only with the hash of their claim facts."));

    /// <summary>
    /// Encodes the image a claim's protected facts embed (#152): the facts in format v1 under the magic <c>ILRI</c>, without
    /// the claim-facts hash, which hashes the payload the image is sealed in. Any hash these facts carry is left out.
    /// </summary>
    internal byte[] EncodeImage() => EncodeAs(ImageMagic, claimFactsHash: null);

    /// <summary>Decodes format v1, strictly.</summary>
    /// <exception cref="InvalidDataException">The bytes are not exactly one valid v1 encoding.</exception>
    internal static LedgerReplayFacts Decode(ReadOnlySpan<byte> bytes) => DecodeAs(bytes, image: false);

    /// <summary>Decodes an image (<see cref="EncodeImage"/>) strictly, to facts with no claim-facts hash.</summary>
    /// <exception cref="InvalidDataException">The bytes are not exactly one valid v1 image.</exception>
    internal static LedgerReplayFacts DecodeImage(ReadOnlySpan<byte> bytes) => DecodeAs(bytes, image: true);

    // The sealed facts and the image share one field order; the image alone has no claim-facts hash field.
    private byte[] EncodeAs(byte[] magic, string? claimFactsHash)
    {
        var fields = new List<byte[]>(FieldsBeforeIdentities + (3 * Identities.Count))
        {
            magic,
            new[] { FormatVersion },
            StrictUtf8.GetBytes(StableCaller),
            StrictUtf8.GetBytes(InteractionKind),
            Encoding.ASCII.GetBytes(IdempotencyToken),
            Encoding.ASCII.GetBytes(Fingerprint),
            Encoding.ASCII.GetBytes(CallerScopeHash),
            Encoding.ASCII.GetBytes(GrantDigest),
        };

        if (claimFactsHash is not null)
        {
            fields.Add(Encoding.ASCII.GetBytes(claimFactsHash));
        }

        fields.Add(AdmissionId.ToByteArray(bigEndian: true));
        fields.Add(BigEndian((uint)Identities.Count));
        foreach (QualifiedIdentity identity in Identities
            .OrderBy(id => id.ShardAlias.Value, StringComparer.Ordinal)
            .ThenBy(id => id.Type.Value, StringComparer.Ordinal)
            .ThenBy(id => id.Id.Value, StringComparer.Ordinal))
        {
            fields.Add(Encoding.ASCII.GetBytes(identity.ShardAlias.Value));
            fields.Add(Encoding.ASCII.GetBytes(identity.Type.Value));
            fields.Add(Encoding.ASCII.GetBytes(identity.Id.Value));
        }

        return PlacementFraming.Frame([.. fields]);
    }

    private static LedgerReplayFacts DecodeAs(ReadOnlySpan<byte> bytes, bool image)
    {
        var reader = new PlacementFraming.FieldReader(bytes, "Malformed ledger replay facts.");
        if (!reader.Next().SequenceEqual(image ? ImageMagic : Magic) || !reader.Next().SequenceEqual([FormatVersion]))
        {
            throw new InvalidDataException(image ? "Not a ledger replay image in format v1." : "Not ledger replay facts in format v1.");
        }

        try
        {
            string stableCaller = StrictUtf8.GetString(reader.Next());
            string interactionKind = StrictUtf8.GetString(reader.Next());
            string token = Ascii(reader.Next());
            string fingerprint = Ascii(reader.Next());
            string callerScopeHash = Ascii(reader.Next());
            string grantDigest = Ascii(reader.Next());
            string? claimFactsHash = image ? null : Ascii(reader.Next());
            ReadOnlySpan<byte> admission = reader.Next();
            ReadOnlySpan<byte> countField = reader.Next();
            if (admission.Length != 16 || countField.Length != sizeof(uint))
            {
                throw new InvalidDataException("Malformed ledger replay facts.");
            }

            uint count = BinaryPrimitives.ReadUInt32BigEndian(countField);
            if (count is 0 or > MaxIdentities)
            {
                throw new InvalidDataException("Malformed ledger replay facts.");
            }

            var identities = new List<QualifiedIdentity>((int)count);
            for (int i = 0; i < count; i++)
            {
                identities.Add(new QualifiedIdentity(
                    ShardAlias.Parse(Ascii(reader.Next())),
                    ResourceType.Parse(Ascii(reader.Next())),
                    ResourceId.Parse(Ascii(reader.Next()))));
            }

            reader.End();
            var facts = new LedgerReplayFacts(
                stableCaller, interactionKind, token, fingerprint, callerScopeHash, grantDigest, new Guid(admission, bigEndian: true), identities, claimFactsHash);

            // The canonical form is unique: anything that decodes but is not re-encoded byte for byte (identities out of
            // order, say) is not this format. The re-encoding is a second full plaintext: cleared whether or not it matches.
            byte[] canonical = image ? facts.EncodeImage() : facts.Encode();
            try
            {
                return canonical.AsSpan().SequenceEqual(bytes)
                    ? facts
                    : throw new InvalidDataException("Malformed ledger replay facts.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(canonical);
            }
        }
        catch (Exception e) when (e is ArgumentException or DecoderFallbackException)
        {
            throw new InvalidDataException("Malformed ledger replay facts.");
        }
    }

    /// <summary>
    /// The associated data sealed facts are bound to (addendum 11, T1): the record binding (the versioned domain, the
    /// ledger key L and the pinned target's shard alias, routing generation and placement epoch, which the store keeps in
    /// plain columns), followed by the service-segment frame a claim-facts payload carries, which holds the key version.
    /// </summary>
    private static byte[] AssociatedData(string ledgerKey, Target target, int keyVersion) =>
    [
        .. PlacementFraming.Frame(
            AssociatedDomain,
            Encoding.ASCII.GetBytes(EvidenceGuard.Sha256Hex(ledgerKey, nameof(ledgerKey))),
            Encoding.UTF8.GetBytes(target.ShardAlias.Value),
            BigEndian((ulong)target.Generation),
            BigEndian((ulong)target.PlacementEpoch)),
        .. ProtectedPayload.ServiceSegmentBinding(keyVersion),
    ];

    private static byte[] BigEndian(ulong value)
    {
        byte[] bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] BigEndian(uint value)
    {
        byte[] bytes = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static string Ascii(ReadOnlySpan<byte> bytes) =>
        bytes.ContainsAnyExceptInRange((byte)0x21, (byte)0x7e)
            ? throw new InvalidDataException("Malformed ledger replay facts.")
            : Encoding.ASCII.GetString(bytes);

    private static string Text(string value, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(value, name);
        try
        {
            return StrictUtf8.GetByteCount(value) <= MaxTextBytes
                ? value
                : throw new ArgumentException($"Must be at most {MaxTextBytes} UTF-8 bytes.", name);
        }
        catch (EncoderFallbackException e)
        {
            throw new ArgumentException("Must be valid UTF-8 text.", name, e);
        }
    }
}
