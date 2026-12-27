using System.Buffers.Binary;
using System.Collections.Frozen;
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
/// caller scope hash and grant digest (64 ASCII lowercase hex each), the admission ID (16 bytes, network order), the
/// identity count (<c>uint32</c>), then each identity's shard alias, type and id, in ordinal order. Decoding is strict:
/// any other shape is refused.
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
    private const int FieldsBeforeIdentities = 10;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Magic = "ILRF"u8.ToArray();
    private static readonly byte[] AssociatedDomain = "Ignixa.Federation/replayFacts/v1"u8.ToArray();

    /// <param name="stableCaller">The nonempty stable caller identity, as in the ledger frame.</param>
    /// <param name="interactionKind">The nonempty interaction kind, as in the ledger frame.</param>
    /// <param name="idempotencyToken">The token from <see cref="IPlacementKeyProtector.ProtectIdempotencyKey"/>, never the raw header.</param>
    /// <param name="fingerprint">The keyed fingerprint of the original canonical request.</param>
    /// <param name="callerScopeHash">The keyed caller scope digest.</param>
    /// <param name="grantDigest">The keyed digest of the effective grant.</param>
    /// <param name="admissionId">The fresh admission ID.</param>
    /// <param name="identities">The exact identities the admission froze, 1 to <see cref="MaxIdentities"/>, all distinct.</param>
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
        IReadOnlyCollection<QualifiedIdentity> identities)
    {
        ArgumentNullException.ThrowIfNull(identities);
        StableCaller = Text(stableCaller, nameof(stableCaller));
        InteractionKind = Text(interactionKind, nameof(interactionKind));
        IdempotencyToken = EvidenceGuard.Sha256Hex(idempotencyToken, nameof(idempotencyToken));
        Fingerprint = EvidenceGuard.Sha256Hex(fingerprint, nameof(fingerprint));
        CallerScopeHash = EvidenceGuard.Sha256Hex(callerScopeHash, nameof(callerScopeHash));
        GrantDigest = EvidenceGuard.Sha256Hex(grantDigest, nameof(grantDigest));
        AdmissionId = EvidenceGuard.Nonempty(admissionId, nameof(admissionId));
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

    /// <summary>Opens sealed facts for the ledger key L.</summary>
    /// <param name="protector">The replay fact protector.</param>
    /// <param name="ledgerKey">The ledger key L the facts were sealed for.</param>
    /// <param name="target">The stored pinned target the facts were sealed with.</param>
    /// <param name="envelope">The stored envelope.</param>
    /// <returns>The facts.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="ledgerKey"/> is not 64 lowercase hex characters.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The facts do not authenticate for this L and key version.</exception>
    /// <exception cref="InvalidDataException">The facts authenticate but are not a valid encoding.</exception>
    public static LedgerReplayFacts Open(IReplayFactProtector protector, string ledgerKey, Target target, ReplayFactsEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(envelope);
        byte[] plaintext = protector.Open(envelope.KeyVersion, envelope.Ciphertext.Span, AssociatedData(ledgerKey, target, envelope.KeyVersion));
        return Decode(plaintext);
    }

    /// <summary>Seals these facts for the ledger key L under the protector's current key version.</summary>
    /// <param name="protector">The replay fact protector.</param>
    /// <param name="ledgerKey">The ledger key L the facts belong to; bound as associated data.</param>
    /// <param name="target">The admission's pinned target, stored in plain columns; bound as associated data.</param>
    /// <returns>The envelope to store.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="protector"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="ledgerKey"/> is not 64 lowercase hex characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The protector's current key version is not positive.</exception>
    public ReplayFactsEnvelope Seal(IReplayFactProtector protector, string ledgerKey, Target target)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(target);
        int version = protector.CurrentKeyVersion;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version, nameof(protector));
        return new ReplayFactsEnvelope(version, protector.Seal(version, Encode(), AssociatedData(ledgerKey, target, version)));
    }

    /// <summary>Returns a redacted description that reveals no fact.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"LedgerReplayFacts {{ Identities = {Identities.Count}, <redacted> }}";

    /// <summary>Encodes the facts in format v1.</summary>
    internal byte[] Encode()
    {
        var fields = new List<byte[]>(FieldsBeforeIdentities + (3 * Identities.Count))
        {
            Magic,
            new[] { FormatVersion },
            StrictUtf8.GetBytes(StableCaller),
            StrictUtf8.GetBytes(InteractionKind),
            Encoding.ASCII.GetBytes(IdempotencyToken),
            Encoding.ASCII.GetBytes(Fingerprint),
            Encoding.ASCII.GetBytes(CallerScopeHash),
            Encoding.ASCII.GetBytes(GrantDigest),
            AdmissionId.ToByteArray(bigEndian: true),
            BigEndian((uint)Identities.Count),
        };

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

    /// <summary>Decodes format v1, strictly.</summary>
    /// <exception cref="InvalidDataException">The bytes are not exactly one valid v1 encoding.</exception>
    internal static LedgerReplayFacts Decode(ReadOnlySpan<byte> bytes)
    {
        var reader = new FieldReader(bytes);
        if (!reader.Next().SequenceEqual(Magic) || !reader.Next().SequenceEqual([FormatVersion]))
        {
            throw new InvalidDataException("Not ledger replay facts in format v1.");
        }

        try
        {
            string stableCaller = StrictUtf8.GetString(reader.Next());
            string interactionKind = StrictUtf8.GetString(reader.Next());
            string token = Ascii(reader.Next());
            string fingerprint = Ascii(reader.Next());
            string callerScopeHash = Ascii(reader.Next());
            string grantDigest = Ascii(reader.Next());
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
                stableCaller, interactionKind, token, fingerprint, callerScopeHash, grantDigest, new Guid(admission, bigEndian: true), identities);

            // The canonical form is unique: anything that decodes but is not re-encoded byte for byte (identities out of
            // order, say) is not this format.
            return facts.Encode().AsSpan().SequenceEqual(bytes)
                ? facts
                : throw new InvalidDataException("Malformed ledger replay facts.");
        }
        catch (Exception e) when (e is ArgumentException or DecoderFallbackException)
        {
            throw new InvalidDataException("Malformed ledger replay facts.");
        }
    }

    /// <summary>
    /// The associated data sealed facts are bound to: the versioned domain, the ledger key L, the pinned target (shard
    /// alias, routing generation and placement epoch, which the store keeps in plain columns) and the key version.
    /// </summary>
    private static byte[] AssociatedData(string ledgerKey, Target target, int keyVersion) =>
        PlacementFraming.Frame(
            AssociatedDomain,
            Encoding.ASCII.GetBytes(EvidenceGuard.Sha256Hex(ledgerKey, nameof(ledgerKey))),
            Encoding.UTF8.GetBytes(target.ShardAlias.Value),
            BigEndian((ulong)target.Generation),
            BigEndian((ulong)target.PlacementEpoch),
            BigEndian((uint)keyVersion));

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

    /// <summary>Reads length-prefixed fields; any read past the end is malformed.</summary>
    private ref struct FieldReader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _rest = bytes;

        public ReadOnlySpan<byte> Next()
        {
            if (_rest.Length < sizeof(uint))
            {
                throw new InvalidDataException("Malformed ledger replay facts.");
            }

            uint length = BinaryPrimitives.ReadUInt32BigEndian(_rest);
            if (length > (uint)(_rest.Length - sizeof(uint)))
            {
                throw new InvalidDataException("Malformed ledger replay facts.");
            }

            ReadOnlySpan<byte> field = _rest.Slice(sizeof(uint), (int)length);
            _rest = _rest[(sizeof(uint) + (int)length)..];
            return field;
        }

        public readonly void End()
        {
            if (!_rest.IsEmpty)
            {
                throw new InvalidDataException("Malformed ledger replay facts.");
            }
        }
    }
}
