using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// One element of a claim's immutable identity map: the exact identity the element at <paramref name="ElementPosition"/>
/// of request entry <paramref name="EntryIndex"/> resolved to. Position 0 is the entry's own identity; a later position is a
/// reference in the entry, resolved before the facts are built, so the raw reference text is never held.
/// </summary>
/// <param name="EntryIndex">The request entry, 0 to <see cref="ClaimFacts.MaxEntries"/> - 1.</param>
/// <param name="ElementPosition">The element within the entry: 0 for its own identity.</param>
/// <param name="Resolved">The exact identity the element resolved to.</param>
public sealed record IdentityMapEntry(int EntryIndex, int ElementPosition, QualifiedIdentity Resolved)
{
    /// <summary>Gets the request entry.</summary>
    public int EntryIndex { get; } = ClaimFacts.Entry(EntryIndex, nameof(EntryIndex));

    /// <summary>Gets the element within the entry.</summary>
    public int ElementPosition { get; } = ElementPosition >= 0 ? ElementPosition : throw new ArgumentOutOfRangeException(nameof(ElementPosition));

    /// <summary>Gets the resolved exact identity.</summary>
    public QualifiedIdentity Resolved { get; } = Resolved ?? throw new ArgumentNullException(nameof(Resolved));
}

/// <summary>The pinned target of one request entry: shard alias, routing generation and placement epoch. Nothing about dispatch.</summary>
/// <param name="EntryIndex">The request entry.</param>
/// <param name="Target">The pinned target.</param>
public sealed record ClaimTarget(int EntryIndex, Target Target)
{
    /// <summary>Gets the request entry.</summary>
    public int EntryIndex { get; } = ClaimFacts.Entry(EntryIndex, nameof(EntryIndex));

    /// <summary>Gets the pinned target.</summary>
    public Target Target { get; } = Target ?? throw new ArgumentNullException(nameof(Target));
}

/// <summary>What one request entry expected of the resource's current version.</summary>
public enum ClaimExpectationKind
{
    /// <summary>No precondition.</summary>
    None = 0,

    /// <summary>The resource must be absent (a create's precondition).</summary>
    Absent = 1,

    /// <summary>The resource's current version must be <see cref="ClaimExpectation.VersionId"/> (<c>If-Match</c>).</summary>
    IfMatch = 2,
}

/// <summary>The expectation of one request entry; only <see cref="ClaimExpectationKind.IfMatch"/> carries a version id.</summary>
public sealed partial record ClaimExpectation
{
    private ClaimExpectation(int entryIndex, ClaimExpectationKind kind, string? versionId)
    {
        EntryIndex = ClaimFacts.Entry(entryIndex, nameof(entryIndex));
        Kind = kind;
        VersionId = versionId;
    }

    /// <summary>Gets the request entry.</summary>
    public int EntryIndex { get; }

    /// <summary>Gets the kind of expectation.</summary>
    public ClaimExpectationKind Kind { get; }

    /// <summary>Gets the expected version id of an <see cref="ClaimExpectationKind.IfMatch"/>, otherwise null.</summary>
    public string? VersionId { get; }

    /// <summary>No precondition on entry <paramref name="entryIndex"/>.</summary>
    /// <param name="entryIndex">The request entry.</param>
    /// <returns>The expectation.</returns>
    public static ClaimExpectation None(int entryIndex) => new(entryIndex, ClaimExpectationKind.None, null);

    /// <summary>Entry <paramref name="entryIndex"/>'s resource must be absent.</summary>
    /// <param name="entryIndex">The request entry.</param>
    /// <returns>The expectation.</returns>
    public static ClaimExpectation Absent(int entryIndex) => new(entryIndex, ClaimExpectationKind.Absent, null);

    /// <summary>Entry <paramref name="entryIndex"/>'s resource must be at <paramref name="versionId"/>.</summary>
    /// <param name="entryIndex">The request entry.</param>
    /// <param name="versionId">A FHIR version id: 1 to 64 of <c>A-Z a-z 0-9 - .</c>.</param>
    /// <returns>The expectation.</returns>
    /// <exception cref="ArgumentException"><paramref name="versionId"/> is not a version id.</exception>
    public static ClaimExpectation IfMatch(int entryIndex, string versionId)
    {
        ArgumentNullException.ThrowIfNull(versionId);
        return VersionIdPattern().IsMatch(versionId)
            ? new(entryIndex, ClaimExpectationKind.IfMatch, versionId)
            : throw new ArgumentException("Not a FHIR version id.", nameof(versionId));
    }

    /// <summary>Returns a description that never reveals the version id.</summary>
    /// <returns>A redacted description.</returns>
    /// <remarks>The version id is protected with the rest of the claim facts; a record's synthesized text would print it.</remarks>
    public override string ToString() =>
        $"ClaimExpectation {{ EntryIndex = {EntryIndex}, Kind = {Kind}, VersionId = {(VersionId is null ? "null" : "<redacted>")} }}";

    [GeneratedRegex(@"\A[A-Za-z0-9\-.]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionIdPattern();
}

/// <summary>
/// A claim's protected facts (#118): what a <c>Claimed</c> admission froze beyond its replay facts, stored only sealed as
/// the payload of the claim's <see cref="EvidenceTransitions.ClaimFacts"/> record. Format v1 holds the admission ID and
/// interaction kind, the identity map, each entry's pinned target and each entry's expectation.
/// </summary>
/// <remarks>
/// <para>
/// Scope: update and delete claims. A create's assigned ids and its reservations (target, sentinel, owner and references
/// to the Placement <c>Reserved</c> records) arrive with the catalog slice that can seal those records; the ledger refuses
/// every create until then.
/// </para>
/// <para>
/// The encoding is the placement framing: the magic <c>ICFP</c>, the format version byte, the admission ID (16 bytes,
/// network order), the interaction kind (strict UTF-8), then three counted lists in entry order: the identity map (entry,
/// position, shard alias, type, id), the targets (entry, alias, generation, placement epoch) and the expectations (entry,
/// kind, version id or empty). Every list is strictly increasing by entry (and position), each entry has exactly one
/// target and one expectation, and decoding is strict: anything else, trailing bytes included, is refused.
/// </para>
/// <para>
/// The sealed payload's associated data frames the label <c>Ignixa.Federation/claimFacts/v1</c>, the transition, the
/// record key, the ledger key L, the admission ID and the key version: only fields the adoption rule requires identical,
/// never a time or a fact string, so an adopted record always opens. Immutable; <see cref="ToString"/> reveals no fact.
/// </para>
/// </remarks>
public sealed class ClaimFacts
{
    /// <summary>The most entries any list may hold.</summary>
    public const int MaxEntries = 1000;

    private const byte FormatVersion = 1;
    private const string Malformed = "Malformed claim facts.";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Magic = "ICFP"u8.ToArray();
    private static readonly byte[] Label = "Ignixa.Federation/claimFacts/v1"u8.ToArray();

    /// <param name="admissionId">The admission the facts belong to.</param>
    /// <param name="interactionKind">The interaction kind, as in the replay facts.</param>
    /// <param name="identityMap">The identity map, strictly increasing by entry then position; copied.</param>
    /// <param name="targets">One target per entry, strictly increasing by entry; copied.</param>
    /// <param name="expectations">One expectation per entry, strictly increasing by entry; copied.</param>
    /// <exception cref="ArgumentException">
    /// A list is empty, holds more than <see cref="MaxEntries"/>, is out of order or repeats a position, or the entries of
    /// the map, the targets and the expectations differ; or the admission or kind is empty.
    /// </exception>
    public ClaimFacts(
        Guid admissionId,
        string interactionKind,
        IReadOnlyList<IdentityMapEntry> identityMap,
        IReadOnlyList<ClaimTarget> targets,
        IReadOnlyList<ClaimExpectation> expectations)
    {
        AdmissionId = EvidenceGuard.Nonempty(admissionId, nameof(admissionId));
        ArgumentException.ThrowIfNullOrEmpty(interactionKind);
        InteractionKind = interactionKind;
        IdentityMap = Copy(identityMap, nameof(identityMap));
        Targets = Copy(targets, nameof(targets));
        Expectations = Copy(expectations, nameof(expectations));
        RequireIncreasing(IdentityMap.Select(e => ((long)e.EntryIndex << 32) | (uint)e.ElementPosition), nameof(identityMap));
        RequireIncreasing(Targets.Select(t => (long)t.EntryIndex), nameof(targets));
        RequireIncreasing(Expectations.Select(e => (long)e.EntryIndex), nameof(expectations));
        int[] entries = [.. IdentityMap.Select(e => e.EntryIndex).Distinct()];
        if (!entries.SequenceEqual(Targets.Select(t => t.EntryIndex)) || !entries.SequenceEqual(Expectations.Select(e => e.EntryIndex))
            || IdentityMap.Count(e => e.ElementPosition == 0) != entries.Length)
        {
            throw new ArgumentException("Every entry needs its own identity, one target and one expectation.", nameof(identityMap));
        }
    }

    /// <summary>Gets the admission the facts belong to.</summary>
    public Guid AdmissionId { get; }

    /// <summary>Gets the interaction kind.</summary>
    public string InteractionKind { get; }

    /// <summary>Gets the identity map.</summary>
    public IReadOnlyList<IdentityMapEntry> IdentityMap { get; }

    /// <summary>Gets each entry's pinned target.</summary>
    public IReadOnlyList<ClaimTarget> Targets { get; }

    /// <summary>Gets each entry's expectation.</summary>
    public IReadOnlyList<ClaimExpectation> Expectations { get; }

    /// <summary>Gets each entry's own identity (map position 0).</summary>
    public IEnumerable<QualifiedIdentity> EntryIdentities => IdentityMap.Where(e => e.ElementPosition == 0).Select(e => e.Resolved);

    /// <summary>
    /// Builds the associated data a claim-facts payload is bound to: the framed label, the transition, the record key, the
    /// ledger key L, the admission ID and the key version.
    /// </summary>
    /// <param name="recordKey">The claim-facts chain's record key, 64 lowercase hex characters.</param>
    /// <param name="ledgerKey">The ledger key L, 64 lowercase hex characters.</param>
    /// <param name="admissionId">The admission ID.</param>
    /// <param name="keyVersion">The positive key version.</param>
    /// <returns>The associated data.</returns>
    public static byte[] AssociatedData(string recordKey, string ledgerKey, Guid admissionId, int keyVersion)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keyVersion);
        return PlacementFraming.Frame(
            Label,
            Encoding.ASCII.GetBytes(EvidenceTransitions.ClaimFacts),
            Encoding.ASCII.GetBytes(EvidenceGuard.Sha256Hex(recordKey, nameof(recordKey))),
            Encoding.ASCII.GetBytes(EvidenceGuard.Sha256Hex(ledgerKey, nameof(ledgerKey))),
            EvidenceGuard.Nonempty(admissionId, nameof(admissionId)).ToByteArray(bigEndian: true),
            BigEndian((uint)keyVersion));
    }

    /// <summary>
    /// Opens a claim-facts payload under the associated data it must have been sealed with, and decodes it strictly.
    /// </summary>
    /// <param name="protector">The replay fact protector.</param>
    /// <param name="payload">The stored payload.</param>
    /// <param name="recordKey">The claim-facts chain's record key, from the record's path.</param>
    /// <param name="ledgerKey">The ledger key L.</param>
    /// <param name="admissionId">The admission ID, from the sealed replay and Claimed facts.</param>
    /// <returns>The facts, whose admission is <paramref name="admissionId"/>.</returns>
    /// <exception cref="CryptographicException">The payload does not authenticate, or the protector failed.</exception>
    /// <exception cref="InvalidDataException">It authenticates but is not valid claim facts for this admission.</exception>
    public static ClaimFacts Open(IReplayFactProtector protector, ProtectedPayload payload, string recordKey, string ledgerKey, Guid admissionId)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(payload);
        byte[] associatedData = AssociatedData(recordKey, ledgerKey, admissionId, payload.KeyVersion);
        byte[] plaintext;
        try
        {
            plaintext = payload.Open(protector, associatedData);
        }
        catch (Exception failure) when (failure is not OperationCanceledException and not CryptographicException)
        {
            throw new CryptographicException("The replay fact protector failed.");
        }

        try
        {
            ClaimFacts facts = Decode(plaintext);
            return facts.AdmissionId == admissionId ? facts : throw new InvalidDataException(Malformed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Seals these facts once, under the protector's current key version, for one claim-facts record.</summary>
    /// <param name="protector">The replay fact protector: a store's counted protector.</param>
    /// <param name="recordKey">The claim-facts chain's record key.</param>
    /// <param name="ledgerKey">The ledger key L.</param>
    /// <returns>The payload; its <see cref="ProtectedPayload.ComputeCiphertextHash"/> is the claim-facts hash.</returns>
    /// <exception cref="ArgumentException">The encoding exceeds <see cref="ProtectedPayload.MaxPlaintextBytes"/>; the protector is not called.</exception>
    /// <exception cref="CryptographicException">The protector failed.</exception>
    public ProtectedPayload Seal(IReplayFactProtector protector, string recordKey, string ledgerKey)
    {
        ArgumentNullException.ThrowIfNull(protector);
        int keyVersion = protector.CurrentKeyVersion;
        byte[] plaintext = Encode();
        try
        {
            return ProtectedPayload.Seal(protector, keyVersion, plaintext, AssociatedData(recordKey, ledgerKey, AdmissionId, keyVersion));
        }
        catch (Exception failure) when (failure is not OperationCanceledException and not CryptographicException and not ArgumentException)
        {
            throw new CryptographicException("The replay fact protector failed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Returns whether these facts belong to the admission: its ID and interaction kind, exactly its identities as the
    /// entries' own identities, and its target for every entry.
    /// </summary>
    internal bool BelongsTo(Guid admissionId, string interactionKind, IReadOnlyCollection<QualifiedIdentity> identities, Target target)
    {
        QualifiedIdentity[] entries = [.. EntryIdentities];
        return AdmissionId == admissionId
            && string.Equals(InteractionKind, interactionKind, StringComparison.Ordinal)
            && entries.Length == identities.Count && entries.ToHashSet().SetEquals(identities)
            && Targets.All(entry => entry.Target == target);
    }

    /// <summary>Returns a redacted description that reveals no fact.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"ClaimFacts {{ Entries = {Targets.Count}, <redacted> }}";

    /// <summary>Encodes the facts in format v1.</summary>
    internal byte[] Encode()
    {
        var fields = new List<byte[]>
        {
            Magic,
            new[] { FormatVersion },
            AdmissionId.ToByteArray(bigEndian: true),
            StrictUtf8.GetBytes(InteractionKind),
            BigEndian((uint)IdentityMap.Count),
        };
        foreach (IdentityMapEntry entry in IdentityMap)
        {
            fields.Add(BigEndian((uint)entry.EntryIndex));
            fields.Add(BigEndian((uint)entry.ElementPosition));
            fields.Add(Encoding.ASCII.GetBytes(entry.Resolved.ShardAlias.Value));
            fields.Add(Encoding.ASCII.GetBytes(entry.Resolved.Type.Value));
            fields.Add(Encoding.ASCII.GetBytes(entry.Resolved.Id.Value));
        }

        fields.Add(BigEndian((uint)Targets.Count));
        foreach (ClaimTarget target in Targets)
        {
            fields.Add(BigEndian((uint)target.EntryIndex));
            fields.Add(Encoding.ASCII.GetBytes(target.Target.ShardAlias.Value));
            fields.Add(BigEndian((ulong)target.Target.Generation));
            fields.Add(BigEndian((ulong)target.Target.PlacementEpoch));
        }

        fields.Add(BigEndian((uint)Expectations.Count));
        foreach (ClaimExpectation expectation in Expectations)
        {
            fields.Add(BigEndian((uint)expectation.EntryIndex));
            fields.Add([(byte)expectation.Kind]);
            fields.Add(Encoding.ASCII.GetBytes(expectation.VersionId ?? string.Empty));
        }

        return PlacementFraming.Frame([.. fields]);
    }

    /// <summary>Decodes format v1, strictly.</summary>
    /// <exception cref="InvalidDataException">The bytes are not exactly one valid v1 encoding.</exception>
    internal static ClaimFacts Decode(ReadOnlySpan<byte> bytes)
    {
        var reader = new PlacementFraming.FieldReader(bytes, Malformed);
        if (!reader.Next().SequenceEqual(Magic) || !reader.Next().SequenceEqual([FormatVersion]))
        {
            throw new InvalidDataException(Malformed);
        }

        try
        {
            ReadOnlySpan<byte> admission = reader.Next();
            if (admission.Length != 16)
            {
                throw new InvalidDataException(Malformed);
            }

            Guid admissionId = new(admission, bigEndian: true);
            string kind = StrictUtf8.GetString(reader.Next());
            var map = new List<IdentityMapEntry>();
            for (uint i = 0, count = Count(reader.Next()); i < count; i++)
            {
                map.Add(new IdentityMapEntry(
                    Int(reader.Next()),
                    Int(reader.Next()),
                    new QualifiedIdentity(ShardAlias.Parse(Ascii(reader.Next())), ResourceType.Parse(Ascii(reader.Next())), ResourceId.Parse(Ascii(reader.Next())))));
            }

            var targets = new List<ClaimTarget>();
            for (uint i = 0, count = Count(reader.Next()); i < count; i++)
            {
                targets.Add(new ClaimTarget(Int(reader.Next()), new Target(ShardAlias.Parse(Ascii(reader.Next())), Long(reader.Next()), Long(reader.Next()))));
            }

            var expectations = new List<ClaimExpectation>();
            for (uint i = 0, count = Count(reader.Next()); i < count; i++)
            {
                int entry = Int(reader.Next());
                ReadOnlySpan<byte> kindByte = reader.Next();
                string versionId = Encoding.ASCII.GetString(reader.Next());
                expectations.Add(kindByte.Length != 1 ? throw new InvalidDataException(Malformed) : (ClaimExpectationKind)kindByte[0] switch
                {
                    ClaimExpectationKind.None when versionId.Length == 0 => ClaimExpectation.None(entry),
                    ClaimExpectationKind.Absent when versionId.Length == 0 => ClaimExpectation.Absent(entry),
                    ClaimExpectationKind.IfMatch => ClaimExpectation.IfMatch(entry, versionId),
                    _ => throw new InvalidDataException(Malformed),
                });
            }

            reader.End();
            var facts = new ClaimFacts(admissionId, kind, map, targets, expectations);

            // The canonical form is unique: anything that decodes but is not re-encoded byte for byte is not this format.
            // The re-encoding is a second full plaintext: cleared whether or not it matches.
            byte[] canonical = facts.Encode();
            try
            {
                return canonical.AsSpan().SequenceEqual(bytes) ? facts : throw new InvalidDataException(Malformed);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(canonical);
            }
        }
        catch (Exception e) when (e is ArgumentException or DecoderFallbackException)
        {
            throw new InvalidDataException(Malformed);
        }
    }

    /// <summary>Checks an entry index against <see cref="MaxEntries"/>.</summary>
    internal static int Entry(int value, string name) =>
        value is >= 0 and < MaxEntries ? value : throw new ArgumentOutOfRangeException(name, value, $"Must be 0 to {MaxEntries - 1}.");

    // A read-only view over a private copy: no caller can cast it back to an array and replace a validated entry.
    private static ReadOnlyCollection<T> Copy<T>(IReadOnlyList<T> items, string name)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(items, name);
        T[] copy = [.. items];
        return copy.Length is > 0 and <= MaxEntries && copy.All(item => item is not null)
            ? Array.AsReadOnly(copy)
            : throw new ArgumentException($"Expected 1 to {MaxEntries} entries, none null.", name);
    }

    private static void RequireIncreasing(IEnumerable<long> keys, string name)
    {
        long previous = -1;
        foreach (long key in keys)
        {
            if (key <= previous)
            {
                throw new ArgumentException("Entries must be strictly increasing, with no repeat.", name);
            }

            previous = key;
        }
    }

    // A list's count is refused above MaxEntries as soon as it is read, before any item is parsed: the constructor refuses
    // every larger list anyway, so an oversized payload costs nothing to refuse.
    private static uint Count(ReadOnlySpan<byte> field) =>
        field.Length == sizeof(uint) && BinaryPrimitives.ReadUInt32BigEndian(field) is var count and <= MaxEntries
            ? count
            : throw new InvalidDataException(Malformed);

    private static int Int(ReadOnlySpan<byte> field) =>
        field.Length == sizeof(uint) && BinaryPrimitives.ReadUInt32BigEndian(field) is var value and <= int.MaxValue
            ? (int)value
            : throw new InvalidDataException(Malformed);

    private static long Long(ReadOnlySpan<byte> field) =>
        field.Length == sizeof(ulong) && BinaryPrimitives.ReadUInt64BigEndian(field) is var value and <= long.MaxValue
            ? (long)value
            : throw new InvalidDataException(Malformed);

    private static string Ascii(ReadOnlySpan<byte> bytes) =>
        bytes.ContainsAnyExceptInRange((byte)0x21, (byte)0x7e) ? throw new InvalidDataException(Malformed) : Encoding.ASCII.GetString(bytes);

    private static byte[] BigEndian(uint value)
    {
        byte[] bytes = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] BigEndian(ulong value)
    {
        byte[] bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }
}
