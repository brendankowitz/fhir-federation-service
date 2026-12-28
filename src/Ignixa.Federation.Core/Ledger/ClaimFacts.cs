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
/// interaction kind, the identity map, each entry's pinned target, each entry's expectation and the claim's placements
/// (a create entry's sentinel and placement key), followed by the claim's replay-fact image (#152), so a rebuild can
/// restore the ledger record, and the pair a create reserved, from this record alone.
/// </summary>
/// <remarks>
/// <para>
/// Scope: update, delete and a single standalone create. A create claim names exactly one entry (a reference is a later
/// position of that entry) and carries exactly one placement, a <c>CreatePair</c> (<see cref="CreateFact"/>); every
/// other kind carries none. Both are rules of the interaction kind, not of the layout, so a bundle that may create (#170)
/// needs no layout change. A <c>CreatePair</c>'s entry expects
/// <see cref="ClaimExpectationKind.Absent"/>, and its placement key places the entry's own identity. Each placement
/// leads with a one-byte tag: <c>CreatePair</c> is 1. Tag 2 is reserved for <c>Register</c> (an identity already on the
/// shard, census) and tag 3 for <c>ReserveExplicit</c> (an import chunk's explicit id); both are refused until their
/// codecs exist (#169), so the decoder refuses every tag but 1.
/// </para>
/// <para>
/// The encoding is the placement framing: the magic <c>ICFP</c>, the format version byte, the admission ID (16 bytes,
/// network order), the interaction kind (strict UTF-8), then four counted lists in entry order: the identity map (entry,
/// position, shard alias, type, id), the targets (entry, alias, generation, placement epoch), the expectations (entry,
/// kind, version id or empty) and the placements (tag, then for <c>CreatePair</c>: entry, the sentinel's canonical ASCII,
/// the placement key's canonical bytes), and last the replay-fact image (<c>ILRI</c>) as one field. Every list is
/// strictly increasing by entry (and position), each entry has exactly one target and one expectation, the image
/// describes the same admission, interaction kind and entry identities and carries no claim-facts hash (the hash is of
/// this payload), and decoding is strict: anything else, trailing bytes included, is refused. The magic and version byte
/// of this plaintext and of the image discriminate their layouts; they are independent of the stored payload's format
/// version. The placements list was added to v1 in place (#164), while evidence format v1 is not frozen, so the version
/// byte stays 1 and a payload sealed before the change no longer decodes.
/// </para>
/// <para>
/// The sealed payload's associated data is the record binding (the framed label <c>Ignixa.Federation/claimFacts/v1</c>,
/// the transition, the record key, the activation ID and the admission ID) followed by the payload's service-segment
/// frame, which holds the key version (addendum 11, T1). Every field is one the adoption rule requires identical, never a
/// time or a fact string, so an adopted record always opens; the ledger key L is not bound, because a rebuild must open
/// the record before it can know L. Immutable; <see cref="ToString"/> reveals no fact.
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

    // The placement tag of a CreatePair. 2 is reserved for Register (an identity already on the shard, census) and 3 for
    // ReserveExplicit (an import chunk's explicit id); both are refused until their codecs exist (#169).
    private const byte CreatePairTag = 1;

    /// <param name="admissionId">The admission the facts belong to.</param>
    /// <param name="interactionKind">The interaction kind, as in the replay facts.</param>
    /// <param name="identityMap">The identity map, strictly increasing by entry then position; copied.</param>
    /// <param name="targets">One target per entry, strictly increasing by entry; copied.</param>
    /// <param name="expectations">One expectation per entry, strictly increasing by entry; copied.</param>
    /// <param name="placements">
    /// The placements, each a <c>CreatePair</c>, strictly increasing by entry; copied. Exactly one for a <c>create</c>
    /// claim, none for any other kind.
    /// </param>
    /// <exception cref="ArgumentException">
    /// A list other than the placements is empty, a list holds more than <see cref="MaxEntries"/>, is out of order or
    /// repeats a position, or the entries of the map, the targets and the expectations differ; or a <c>create</c> names
    /// more than one entry; or the placements are not exactly one for a <c>create</c> and none otherwise, or a placement
    /// names an entry that does not exist, whose expectation is not <see cref="ClaimExpectationKind.Absent"/>, or whose
    /// own identity its placement key does not place; or the admission or kind is empty.
    /// </exception>
    public ClaimFacts(
        Guid admissionId,
        string interactionKind,
        IReadOnlyList<IdentityMapEntry> identityMap,
        IReadOnlyList<ClaimTarget> targets,
        IReadOnlyList<ClaimExpectation> expectations,
        IReadOnlyList<CreateFact> placements)
    {
        AdmissionId = EvidenceGuard.Nonempty(admissionId, nameof(admissionId));
        ArgumentException.ThrowIfNullOrEmpty(interactionKind);
        InteractionKind = interactionKind;
        IdentityMap = Copy(identityMap, nameof(identityMap));
        Targets = Copy(targets, nameof(targets));
        Expectations = Copy(expectations, nameof(expectations));
        Placements = Copy(placements, nameof(placements), minimum: 0);
        RequireIncreasing(IdentityMap.Select(e => ((long)e.EntryIndex << 32) | (uint)e.ElementPosition), nameof(identityMap));
        RequireIncreasing(Targets.Select(t => (long)t.EntryIndex), nameof(targets));
        RequireIncreasing(Expectations.Select(e => (long)e.EntryIndex), nameof(expectations));
        RequireIncreasing(Placements.Select(c => (long)c.Entry), nameof(placements));
        int[] entries = [.. IdentityMap.Select(e => e.EntryIndex).Distinct()];
        if (!entries.SequenceEqual(Targets.Select(t => t.EntryIndex)) || !entries.SequenceEqual(Expectations.Select(e => e.EntryIndex))
            || IdentityMap.Count(e => e.ElementPosition == 0) != entries.Length)
        {
            throw new ArgumentException("Every entry needs its own identity, one target and one expectation.", nameof(identityMap));
        }

        if (Placements.Count != PlacementsOf(InteractionKind))
        {
            throw new ArgumentException("A create claim carries exactly one placement, and any other kind none.", nameof(placements));
        }

        // A standalone create is one entry, as its admission binding is one identity (AdmissionBinding): a reference is a
        // later position of that entry, never another entry. A bundle that may create (#170) changes this rule.
        if (IsCreate(InteractionKind) && entries.Length != 1)
        {
            throw new ArgumentException("A create claim names exactly one entry.", nameof(identityMap));
        }

        foreach (CreateFact create in Placements)
        {
            QualifiedIdentity target = IdentityMap.FirstOrDefault(e => e.EntryIndex == create.Entry && e.ElementPosition == 0)?.Resolved
                ?? throw new ArgumentException("A placement names an entry the claim does not have.", nameof(placements));
            if (Expectations.First(e => e.EntryIndex == create.Entry).Kind != ClaimExpectationKind.Absent)
            {
                throw new ArgumentException("A create entry expects its resource to be absent.", nameof(placements));
            }

            PlacementGuard.KeyFor(create.Key, target.Type, target.Id, nameof(placements));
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

    /// <summary>
    /// Gets the placements, each a <c>CreatePair</c>: a create entry's sentinel and placement key. One for a <c>create</c>
    /// claim, otherwise none.
    /// </summary>
    public IReadOnlyList<CreateFact> Placements { get; }

    /// <summary>Gets each entry's own identity (map position 0).</summary>
    public IEnumerable<QualifiedIdentity> EntryIdentities => IdentityMap.Where(e => e.ElementPosition == 0).Select(e => e.Resolved);

    /// <summary>Gets the frozen sentinel map the placements hold: each create entry's own identity and its sentinel.</summary>
    internal Dictionary<QualifiedIdentity, SentinelId> Sentinels =>
        Placements.ToDictionary(create => EntryIdentity(create.Entry), create => create.Sentinel);

    /// <summary>Gets entry <paramref name="entry"/>'s own identity (map position 0); the entry exists.</summary>
    internal QualifiedIdentity EntryIdentity(int entry) => IdentityMap.First(e => e.EntryIndex == entry && e.ElementPosition == 0).Resolved;

    /// <summary>Gets entry <paramref name="entry"/>'s pinned target; the entry exists.</summary>
    internal Target TargetOf(int entry) => Targets.First(t => t.EntryIndex == entry).Target;

    /// <summary>
    /// Builds the full associated data a claim-facts payload is bound to: the record binding (the framed label, the
    /// transition, the record key, the activation ID and the admission ID) followed by the service-segment frame that
    /// holds the key version.
    /// </summary>
    /// <param name="recordKey">The claim-facts chain's record key, 64 lowercase hex characters.</param>
    /// <param name="activationId">The activation the record is written under.</param>
    /// <param name="admissionId">The admission ID.</param>
    /// <param name="keyVersion">The positive key version.</param>
    /// <returns>The associated data, as the protector receives it.</returns>
    public static byte[] AssociatedData(string recordKey, Guid activationId, Guid admissionId, int keyVersion)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keyVersion);
        return [.. RecordBinding(recordKey, activationId, admissionId), .. ProtectedPayload.ServiceSegmentBinding(keyVersion)];
    }

    /// <summary>
    /// Opens a claim-facts payload under the associated data it must have been sealed with, and decodes it and its
    /// replay-fact image strictly.
    /// </summary>
    /// <param name="protector">The replay fact protector.</param>
    /// <param name="payload">The stored payload.</param>
    /// <param name="recordKey">The claim-facts chain's record key, from the record's path.</param>
    /// <param name="activationId">The activation the record was written under, from its envelope.</param>
    /// <param name="admissionId">The admission ID, from the <c>Claimed</c> record or the sealed replay facts.</param>
    /// <returns>
    /// The facts, whose admission is <paramref name="admissionId"/>, and the replay-fact image they carry, which has no
    /// claim-facts hash.
    /// </returns>
    /// <exception cref="CryptographicException">The payload does not authenticate, or the protector failed.</exception>
    /// <exception cref="InvalidDataException">It authenticates but is not valid claim facts for this admission.</exception>
    public static (ClaimFacts Claim, LedgerReplayFacts Image) Open(
        IReplayFactProtector protector, ProtectedPayload payload, string recordKey, Guid activationId, Guid admissionId)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(payload);
        byte[] plaintext = OpenPlaintext(protector, payload, RecordBinding(recordKey, activationId, admissionId));
        try
        {
            (ClaimFacts claim, LedgerReplayFacts image) = Decode(plaintext);
            return claim.AdmissionId == admissionId ? (claim, image) : throw new InvalidDataException(Malformed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Seals these facts and the claim's replay-fact image once, under the protector's current key version, for one
    /// claim-facts record.
    /// </summary>
    /// <param name="protector">The replay fact protector: a store's counted protector.</param>
    /// <param name="recordKey">The claim-facts chain's record key.</param>
    /// <param name="activationId">The activation the record is written under.</param>
    /// <param name="replay">The claim's replay facts as the admission built them, before the claim-facts hash is known.</param>
    /// <returns>The payload; its <see cref="ProtectedPayload.ComputePayloadHash"/> is the claim-facts hash.</returns>
    /// <exception cref="ArgumentException">
    /// The replay facts already carry a claim-facts hash, or describe another admission, interaction kind or set of
    /// identities; or the encoding exceeds <see cref="ProtectedPayload.MaxPlaintextBytes"/>. The protector is not called.
    /// </exception>
    /// <exception cref="CryptographicException">The protector failed.</exception>
    public ProtectedPayload Seal(IReplayFactProtector protector, string recordKey, Guid activationId, LedgerReplayFacts replay)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(replay);
        if (replay.ClaimFactsHash is not null || !Describes(replay))
        {
            throw new ArgumentException("The replay facts must be this claim's, with no claim-facts hash yet.", nameof(replay));
        }

        byte[] binding = RecordBinding(recordKey, activationId, AdmissionId);
        int keyVersion = protector.CurrentKeyVersion;
        byte[] plaintext = Encode(replay);
        try
        {
            return ProtectedPayload.Seal(protector, keyVersion, plaintext, binding);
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
    /// entries' own identities, its target for every entry, and exactly its frozen sentinel map as the placements (each
    /// create entry's own identity with its sentinel, and no other).
    /// </summary>
    internal bool BelongsTo(
        Guid admissionId,
        string interactionKind,
        IReadOnlyCollection<QualifiedIdentity> identities,
        Target target,
        IReadOnlyDictionary<QualifiedIdentity, SentinelId> sentinels)
    {
        QualifiedIdentity[] entries = [.. EntryIdentities];
        return AdmissionId == admissionId
            && string.Equals(InteractionKind, interactionKind, StringComparison.Ordinal)
            && entries.Length == identities.Count && entries.ToHashSet().SetEquals(identities)
            && Targets.All(entry => entry.Target == target)
            && Placements.Count == sentinels.Count
            && Placements.All(create => sentinels.TryGetValue(EntryIdentity(create.Entry), out SentinelId? sentinel) && sentinel == create.Sentinel);
    }

    /// <summary>Returns a redacted description that reveals no fact.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"ClaimFacts {{ Entries = {Targets.Count}, <redacted> }}";

    /// <summary>Encodes the facts in format v1, followed by the replay-fact image.</summary>
    /// <param name="image">The claim's replay facts; their image is encoded, without any claim-facts hash.</param>
    internal byte[] Encode(LedgerReplayFacts image)
    {
        byte[] imageBytes = image.EncodeImage();
        try
        {
            return PlacementFraming.Frame([.. Fields(), imageBytes]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(imageBytes);
        }
    }

    /// <summary>Decodes format v1 and its trailing replay-fact image, strictly.</summary>
    /// <exception cref="InvalidDataException">
    /// The bytes are not exactly one valid v1 encoding, or the image is not a valid image of this claim.
    /// </exception>
    internal static (ClaimFacts Claim, LedgerReplayFacts Image) Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var reader = new PlacementFraming.FieldReader(bytes, Malformed);
            ClaimFacts facts = ReadClaim(ref reader);
            LedgerReplayFacts image = LedgerReplayFacts.DecodeImage(reader.Next());
            reader.End();
            if (!facts.Describes(image))
            {
                throw new InvalidDataException(Malformed);
            }

            // The canonical form is unique: anything that decodes but is not re-encoded byte for byte is not this format.
            // The re-encoding is a second full plaintext: cleared whether or not it matches.
            byte[] canonical = facts.Encode(image);
            try
            {
                return canonical.AsSpan().SequenceEqual(bytes) ? (facts, image) : throw new InvalidDataException(Malformed);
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

    // The record binding: every field the adoption rule requires identical. ProtectedPayload appends the segment frame.
    private static byte[] RecordBinding(string recordKey, Guid activationId, Guid admissionId) =>
        PlacementFraming.Frame(
            Label,
            Encoding.ASCII.GetBytes(EvidenceTransitions.ClaimFacts),
            Encoding.ASCII.GetBytes(EvidenceGuard.Sha256Hex(recordKey, nameof(recordKey))),
            EvidenceGuard.Nonempty(activationId, nameof(activationId)).ToByteArray(bigEndian: true),
            EvidenceGuard.Nonempty(admissionId, nameof(admissionId)).ToByteArray(bigEndian: true));

    private static byte[] OpenPlaintext(IReplayFactProtector protector, ProtectedPayload payload, byte[] recordBinding)
    {
        try
        {
            return payload.Open(protector, recordBinding);
        }
        catch (Exception failure) when (failure is not OperationCanceledException and not CryptographicException)
        {
            throw new CryptographicException("The replay fact protector failed.");
        }
    }

    // Whether the replay facts describe this claim: its admission, its interaction kind and exactly its entries' identities.
    private bool Describes(LedgerReplayFacts replay)
    {
        QualifiedIdentity[] entries = [.. EntryIdentities];
        return replay.AdmissionId == AdmissionId
            && string.Equals(replay.InteractionKind, InteractionKind, StringComparison.Ordinal)
            && entries.Length == replay.Identities.Count && replay.Identities.SetEquals(entries);
    }

    // The format v1 fields before the image.
    private List<byte[]> Fields()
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

        fields.Add(BigEndian((uint)Placements.Count));
        foreach (CreateFact create in Placements)
        {
            fields.Add([CreatePairTag]);
            fields.Add(BigEndian((uint)create.Entry));
            fields.Add(Encoding.ASCII.GetBytes(create.Sentinel.Value.Value));
            fields.Add(Convert.FromHexString(create.Key.Value));
        }

        return fields;
    }

    // Reads the format v1 fields before the image. Throws InvalidDataException, ArgumentException or
    // DecoderFallbackException; the callers map every one to malformed.
    private static ClaimFacts ReadClaim(ref PlacementFraming.FieldReader reader)
    {
        if (!reader.Next().SequenceEqual(Magic) || !reader.Next().SequenceEqual([FormatVersion]))
        {
            throw new InvalidDataException(Malformed);
        }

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

        // The placements count is the kind's, checked as soon as it is read: no placement is parsed for a kind that has none.
        uint placementCount = Count(reader.Next());
        if (placementCount != PlacementsOf(kind))
        {
            throw new InvalidDataException(Malformed);
        }

        var placements = new List<CreateFact>();
        for (uint i = 0; i < placementCount; i++)
        {
            // Only CreatePair is implemented; the tags reserved for #169, and every other, are malformed.
            if (!reader.Next().SequenceEqual([CreatePairTag]))
            {
                throw new InvalidDataException(Malformed);
            }

            int entry = Int(reader.Next());
            SentinelId sentinel = SentinelId.TryParse(Ascii(reader.Next()), out SentinelId? parsed) ? parsed : throw new InvalidDataException(Malformed);
            PlacementKey key = PlacementKey.Parse(Convert.ToHexStringLower(reader.Next()));
            placements.Add(new CreateFact(entry, sentinel, key));
        }

        return new ClaimFacts(admissionId, kind, map, targets, expectations, placements);
    }

    // How many placements a claim of this kind carries: one CreatePair for a standalone create, none for any other kind.
    // A bundle that may create (#170) changes this rule, not the layout.
    private static int PlacementsOf(string interactionKind) => IsCreate(interactionKind) ? 1 : 0;

    private static bool IsCreate(string interactionKind) => string.Equals(interactionKind, "create", StringComparison.Ordinal);

    /// <summary>Checks an entry index against <see cref="MaxEntries"/>.</summary>
    internal static int Entry(int value, string name) =>
        value is >= 0 and < MaxEntries ? value : throw new ArgumentOutOfRangeException(name, value, $"Must be 0 to {MaxEntries - 1}.");

    // A read-only view over a private copy: no caller can cast it back to an array and replace a validated entry.
    private static ReadOnlyCollection<T> Copy<T>(IReadOnlyList<T> items, string name, int minimum = 1)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(items, name);
        T[] copy = [.. items];
        return copy.Length >= minimum && copy.Length <= MaxEntries && copy.All(item => item is not null)
            ? Array.AsReadOnly(copy)
            : throw new ArgumentException($"Expected {minimum} to {MaxEntries} entries, none null.", name);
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
