using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>A change and the actual predecessor receipt (absent only at genesis). The hashes bind the replay facts.</summary>
public sealed record ManifestMember
{
    /// <summary>Checks the logical link independently of the physical attempt that wrote the predecessor.</summary>
    public ManifestMember(EvidenceReceipt receipt, EvidenceReceipt? predecessor)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (predecessor is null ? receipt.Sequence != 1 :
            predecessor.Chain != receipt.Chain || predecessor.Sequence != receipt.Sequence - 1)
        {
            throw new ArgumentException("Expected the preceding receipt on this chain.", nameof(predecessor));
        }

        Receipt = receipt;
        Predecessor = predecessor;
    }

    /// <summary>Gets the actual member receipt.</summary>
    public EvidenceReceipt Receipt { get; }

    /// <summary>Gets the preceding canonical or in-unit receipt, absent at genesis.</summary>
    public EvidenceReceipt? Predecessor { get; }
}

/// <summary>The complete dependency-ordered frozen unit before final version allocation.</summary>
/// <remarks>
/// A unit is bounded at <see cref="MaxMembers"/> changes and <see cref="MaxAffectedKeys"/> locks. Both are refused
/// before any evidence is appended: the lock set when it is built (<see cref="PlacementLockSet.MaxKeys"/>), before the
/// unit takes its locks, and the changes when the unit freezes and binds them (<see cref="ComputeUnitBinding"/>). The
/// constructor and <see cref="Decode"/> enforce the same bounds, so every manifest encodes within
/// <see cref="MaxManifestBytes"/>.
/// </remarks>
public sealed class EvidenceManifest
{
    /// <summary>
    /// The most members, and so the most changes in one unit: 8,192. The largest supported unit, a bundle of 1,000
    /// creates, has 3,002 under the current catalog and ledger derivations (three per create, two for the claim). It
    /// also bounds the external predecessors' attempts in <see cref="Dependencies"/>, since each is named by a member;
    /// <see cref="MaxReliedOnDependencies"/> bounds the rest.
    /// </summary>
    public const int MaxMembers = 8192;

    /// <summary>
    /// The most relied-on dependencies: 64. These are the <see cref="Dependencies"/> that are not an external
    /// predecessor's attempt, such as the sealed control attempts a dispatch authorization relies on (the issuer's
    /// latest membership attempt and the target shard's latest epoch attempt).
    /// </summary>
    public const int MaxReliedOnDependencies = 64;

    /// <summary>The most affected keys: the bound on every unit's lock set, <see cref="PlacementLockSet.MaxKeys"/>.</summary>
    public const int MaxAffectedKeys = PlacementLockSet.MaxKeys;

    /// <summary>
    /// The most bytes a stored manifest may have: 8 MiB, above the largest legal manifest (<see cref="MaxMembers"/>
    /// members with predecessors and 19-digit sequences, as many predecessor dependencies plus
    /// <see cref="MaxReliedOnDependencies"/> relied-on ones, and <see cref="MaxAffectedKeys"/> keys with 64-character
    /// key IDs: about 6.7 MB). <see cref="Decode"/> refuses a longer document before reading it.
    /// </summary>
    public const int MaxManifestBytes = 8 * 1024 * 1024;

    /// <summary>Captures actual durable members, the complete frozen lock set and prior manifest dependencies.</summary>
    /// <param name="attemptId">The physical attempt.</param>
    /// <param name="activationId">The writing activation.</param>
    /// <param name="unitBinding">The unit binding; see <see cref="ComputeUnitBinding"/>.</param>
    /// <param name="members">Every durable member in dependency order, at most <see cref="MaxMembers"/>; copied.</param>
    /// <param name="affectedKeys">
    /// The unit's complete frozen <see cref="IPlacementUnitOfWork.Locks"/>, already canonical: nonempty, at most
    /// <see cref="MaxAffectedKeys"/>, distinct, in canonical lock order and from one identity-key lineage. It is checked,
    /// never normalized, so a persisted manifest that is not canonical is rejected rather than repaired. Copied.
    /// </param>
    /// <param name="dependencies">
    /// The prior manifests this unit relies on, in <see cref="CanonicalDependencyOrder"/>: distinct prior attempts,
    /// every external predecessor's attempt among them, and at most <see cref="MaxReliedOnDependencies"/> others; see
    /// <see cref="Dependencies"/>. Checked, never sorted; copied.
    /// </param>
    /// <exception cref="ArgumentException">An argument breaks one of the invariants above.</exception>
    public EvidenceManifest(Guid attemptId, Guid activationId, string unitBinding, IReadOnlyList<ManifestMember> members,
        IReadOnlyList<PlacementLockKey> affectedKeys, IReadOnlyList<ManifestReceipt> dependencies)
    {
        AttemptId = EvidenceGuard.Nonempty(attemptId, nameof(attemptId));
        ActivationId = EvidenceGuard.Nonempty(activationId, nameof(activationId));
        UnitBinding = EvidenceGuard.Sha256Hex(unitBinding, nameof(unitBinding));
        Members = Array.AsReadOnly(members.ToArray());
        AffectedKeys = PlacementLockSet.FromCanonical(affectedKeys, nameof(affectedKeys));
        Dependencies = Array.AsReadOnly(dependencies.ToArray());
        if (Members.Count == 0 || Members.Count > MaxMembers)
        {
            throw new ArgumentException($"A manifest has 1 to {MaxMembers} members; an unchanged unit has none.", nameof(members));
        }

        // Strictly ascending in the canonical order, so also distinct; never this attempt.
        for (int i = 0; i < Dependencies.Count; i++)
        {
            if (Dependencies[i] is not { } dependency || dependency.AttemptId == attemptId
                || (i > 0 && CompareAttempts(Dependencies[i - 1].AttemptId, dependency.AttemptId) >= 0))
            {
                throw new ArgumentException(
                    "Dependencies must be distinct prior attempts in ascending ordinal order of their lowercase D form.", nameof(dependencies));
            }
        }

        var dependencyAttempts = Dependencies.Select(d => d.AttemptId).ToHashSet();
        var predecessorAttempts = new HashSet<Guid>();
        var heads = new Dictionary<string, EvidenceReceipt>(StringComparer.Ordinal);
        foreach (ManifestMember member in Members)
        {
            if (member is null || member.Receipt.AttemptId != attemptId)
            {
                throw new ArgumentException("Member does not belong to this attempt.", nameof(members));
            }

            string chain = member.Receipt.Chain;
            if (heads.TryGetValue(chain, out EvidenceReceipt? prior)
                ? member.Predecessor != prior
                : member.Predecessor is { } external && !dependencyAttempts.Contains(external.AttemptId))
            {
                throw new ArgumentException("Missing or inconsistent predecessor dependency.", nameof(members));
            }

            if (prior is null && member.Predecessor is { } predecessor)
            {
                predecessorAttempts.Add(predecessor.AttemptId);
            }

            heads[chain] = member.Receipt;
        }

        // Every predecessor attempt is a dependency, so the rest are the relied-on ones.
        if (Dependencies.Count - predecessorAttempts.Count > MaxReliedOnDependencies)
        {
            throw new ArgumentException(
                $"A manifest relies on at most {MaxReliedOnDependencies} attempts besides its external predecessors'.", nameof(dependencies));
        }

        CatalogMutations = Array.AsReadOnly(Members.Select(m => m.Receipt).Where(r => r.Chain.StartsWith(CatalogChainPrefix, StringComparison.Ordinal)).ToArray());
    }

    // The chain prefix of the Placement stream's records: the catalog's effective changes.
    private const string CatalogChainPrefix = "placement/";

    /// <summary>Gets the physical attempt.</summary>
    public Guid AttemptId { get; }

    /// <summary>Gets the writing activation.</summary>
    public Guid ActivationId { get; }

    /// <summary>Gets the unit binding: the digest of the ordered logical membership; see <see cref="ComputeUnitBinding"/>.</summary>
    public string UnitBinding { get; }

    /// <summary>Gets every change, including ledger-only changes, in dependency order.</summary>
    public IReadOnlyList<ManifestMember> Members { get; }

    /// <summary>
    /// Gets the complete frozen lock set K: keyed lock identifiers only, including absent keys, every transaction
    /// entry and every evidence head. It holds no reversible bytes. Pending-seal obligations persist the same set, and
    /// recovery reacquires exactly this set. Control keys (classes 5 and 6) are never in it: the Part 1 candidate
    /// excludes control-bearing units and reserves the optional <c>controlKeys</c> member for them (decisions, Addendum 14, #180;
    /// control evidence is tracked in #187).
    /// </summary>
    public PlacementLockSet AffectedKeys { get; }

    /// <summary>
    /// Gets the prior manifests this unit relies on: one set in one order. The attempts are distinct and strictly
    /// ascending by the ordinal order of their lowercase <c>D</c> form (<see cref="CanonicalDependencyOrder"/>; SQL
    /// Server's <c>uniqueidentifier</c> order differs). The set holds every external predecessor's attempt and may hold up to
    /// <see cref="MaxReliedOnDependencies"/> other relied-on attempts. The relied-on ones are the set minus the
    /// predecessors' attempts; nothing else marks them.
    /// </summary>
    public IReadOnlyList<ManifestReceipt> Dependencies { get; }

    /// <summary>
    /// Gets the receipts of the Placement-stream members, the catalog's effective changes, in manifest order. Their count
    /// is n, the number of catalog versions the unit's committed range must cover (version First + i maps to the i-th);
    /// it is derived here, never supplied by a caller. Empty for a ledger-only unit.
    /// </summary>
    public IReadOnlyList<EvidenceReceipt> CatalogMutations { get; }

    /// <summary>
    /// Orders dependencies canonically for <see cref="Dependencies"/>: ascending by
    /// <see cref="string.CompareOrdinal(string, string)"/> of each attempt's lowercase <c>D</c> form. A builder calls
    /// this; the constructor only checks the order, so a stored manifest that is out of order is refused, not repaired.
    /// </summary>
    /// <param name="dependencies">The dependencies, in any order.</param>
    /// <returns>A new array of the same dependencies in canonical order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="dependencies"/> or one of its items is null.</exception>
    public static ManifestReceipt[] CanonicalDependencyOrder(IEnumerable<ManifestReceipt> dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        ManifestReceipt[] ordered = [.. dependencies];
        if (ordered.Any(d => d is null))
        {
            throw new ArgumentNullException(nameof(dependencies), "A dependency cannot be null.");
        }

        Array.Sort(ordered, (x, y) => CompareAttempts(x.AttemptId, y.AttemptId));
        return ordered;
    }

    /// <summary>
    /// Computes the unit binding that every record of a frozen unit carries: SHA-256 over the length-prefixed domain
    /// <c>Ignixa.Federation/unitBinding/v1</c> followed, for each change in order, by its stream name, keyed record key
    /// bytes, big-endian sequence and transition.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the logical membership participates; the activation, time and facts do not. The inputs are already keyed
    /// record identifiers, so the binding reveals no guessable identifier.
    /// </para>
    /// <para>
    /// A unit binds its changes when it freezes, before its first append, so this is where a unit with more than
    /// <see cref="MaxMembers"/> changes is refused: its manifest could not hold them, and nothing has been written yet.
    /// </para>
    /// </remarks>
    /// <param name="changes">The 1 to <see cref="MaxMembers"/> frozen changes in dependency order.</param>
    /// <returns>64 lowercase hex characters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="changes"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="changes"/> is empty, holds more than <see cref="MaxMembers"/> changes or holds a null.
    /// </exception>
    public static string ComputeUnitBinding(IReadOnlyList<EvidenceDraft> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
        {
            throw new ArgumentException("An unchanged unit has no binding.", nameof(changes));
        }

        if (changes.Count > MaxMembers)
        {
            throw new ArgumentException($"A unit holds at most {MaxMembers} changes.", nameof(changes));
        }

        var fields = new List<byte[]>(1 + (4 * changes.Count)) { "Ignixa.Federation/unitBinding/v1"u8.ToArray() };
        foreach (EvidenceDraft change in changes)
        {
            if (change is null)
            {
                throw new ArgumentException("Changes must not contain null.", nameof(changes));
            }

            byte[] sequence = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(sequence, change.Sequence);
            fields.Add(change.Stream == EvidenceStream.Placement ? "placement"u8.ToArray() : "ledger"u8.ToArray());
            fields.Add(Convert.FromHexString(change.RecordKey));
            fields.Add(sequence);
            fields.Add(Encoding.UTF8.GetBytes(change.Transition));
        }

        return Convert.ToHexStringLower(SHA256.HashData(PlacementFraming.Frame([.. fields])));
    }

    /// <summary>
    /// Decodes stored manifest bytes named by <paramref name="receipt"/>, accepting only the canonical bytes of a valid
    /// manifest of that attempt.
    /// </summary>
    /// <remarks>
    /// The checks, in order: the length is at most <see cref="MaxManifestBytes"/>; every byte is printable ASCII,
    /// 0x20 to 0x7E (<see cref="EvidenceFormat"/>); the SHA-256 is the receipt's content
    /// hash; each member is read by its expected name at its expected position, unescaped, with no list longer than its
    /// cap (for dependencies, the distinct external predecessor attempts plus <see cref="MaxReliedOnDependencies"/>);
    /// the format version is one this build reads; the manifest is built through the public constructors, so every
    /// invariant re-runs (each receipt's path, each predecessor's chain position, the canonical lock set and the
    /// dependencies' order, completeness and relied-on cap); its re-encoding equals the stored bytes; and its attempt is
    /// the receipt's.
    /// </remarks>
    /// <param name="utf8">The stored bytes.</param>
    /// <param name="receipt">The receipt the bytes were read under.</param>
    /// <returns>The manifest.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="receipt"/> is null.</exception>
    /// <exception cref="InvalidDataException">
    /// The bytes are not a canonical, in-bounds manifest of the receipt's attempt with its content hash. The message is
    /// fixed and there is no inner exception.
    /// </exception>
    public static EvidenceManifest Decode(ReadOnlySpan<byte> utf8, ManifestReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        try
        {
            CanonicalJson.Expect(utf8.Length <= MaxManifestBytes);
            CanonicalJson.ExpectPrintableAscii(utf8);
            CanonicalJson.Expect(string.Equals(
                Convert.ToHexStringLower(SHA256.HashData(utf8)), receipt.ContentHash, StringComparison.Ordinal));

            Utf8JsonReader reader = CanonicalJson.Reader(utf8);
            CanonicalJson.StartObject(ref reader);
            CanonicalJson.Property(ref reader, "formatVersion"u8);
            EvidenceFormat.EnsureReadable(checked((int)CanonicalJson.Int64(ref reader)));
            CanonicalJson.Property(ref reader, "attemptId"u8);
            Guid attemptId = CanonicalJson.Guid(ref reader);
            CanonicalJson.Property(ref reader, "activationId"u8);
            Guid activationId = CanonicalJson.Guid(ref reader);
            CanonicalJson.Property(ref reader, "unitBinding"u8);
            string unitBinding = CanonicalJson.String(ref reader);

            CanonicalJson.Property(ref reader, "members"u8);
            CanonicalJson.StartArray(ref reader);
            var members = new List<ManifestMember>();
            while (!CanonicalJson.TryEndArray(ref reader))
            {
                CanonicalJson.Expect(members.Count < MaxMembers);
                CanonicalJson.StartObject(ref reader);
                EvidenceReceipt member = ReadReceipt(ref reader);
                EvidenceReceipt? predecessor = null;
                if (CanonicalJson.TryProperty(ref reader, "predecessor"u8))
                {
                    CanonicalJson.StartObject(ref reader);
                    predecessor = ReadReceipt(ref reader);
                    CanonicalJson.EndObject(ref reader);
                }

                CanonicalJson.EndObject(ref reader);
                members.Add(new ManifestMember(member, predecessor));
            }

            CanonicalJson.Property(ref reader, "affectedKeys"u8);
            CanonicalJson.StartArray(ref reader);
            var keys = new List<PlacementLockKey>();
            while (!CanonicalJson.TryEndArray(ref reader))
            {
                CanonicalJson.Expect(keys.Count < MaxAffectedKeys);
                CanonicalJson.StartObject(ref reader);
                CanonicalJson.Property(ref reader, "class"u8);
                var lockClass = (PlacementLockClass)checked((int)CanonicalJson.Int64(ref reader));
                CanonicalJson.Property(ref reader, "keyed"u8);
                string keyed = CanonicalJson.String(ref reader);
                CanonicalJson.Property(ref reader, "keyId"u8);
                string keyId = CanonicalJson.String(ref reader);
                CanonicalJson.Property(ref reader, "keyFormatVersion"u8);
                int keyFormatVersion = checked((int)CanonicalJson.Int64(ref reader));
                CanonicalJson.EndObject(ref reader);
                keys.Add(PlacementLockKey.Parse(keyFormatVersion, lockClass, keyed, keyId));
            }

            CanonicalJson.Property(ref reader, "dependencies"u8);
            CanonicalJson.StartArray(ref reader);
            var dependencies = new List<ManifestReceipt>();

            // At most every distinct external predecessor attempt plus the relied-on cap; the constructor checks exactly.
            int dependencyCap = members
                .Select(m => m.Predecessor?.AttemptId)
                .Where(a => a is { } prior && prior != attemptId)
                .Distinct()
                .Count() + MaxReliedOnDependencies;
            while (!CanonicalJson.TryEndArray(ref reader))
            {
                CanonicalJson.Expect(dependencies.Count < dependencyCap);
                CanonicalJson.StartObject(ref reader);
                CanonicalJson.Property(ref reader, "attemptId"u8);
                Guid dependency = CanonicalJson.Guid(ref reader);
                CanonicalJson.Property(ref reader, "contentHash"u8);
                dependencies.Add(new ManifestReceipt(dependency, CanonicalJson.String(ref reader)));
                CanonicalJson.EndObject(ref reader);
            }

            CanonicalJson.EndObject(ref reader);
            CanonicalJson.End(ref reader);

            var manifest = new EvidenceManifest(attemptId, activationId, unitBinding, members, keys, dependencies);
            CanonicalJson.Expect(manifest.Encode().AsSpan().SequenceEqual(utf8));
            CanonicalJson.Expect(attemptId == receipt.AttemptId);
            return manifest;
        }
        catch (Exception failure) when (CanonicalJson.IsDecodeFailure(failure))
        {
            throw CanonicalJson.Malformed();
        }
    }

    /// <summary>Encodes the manifest as its canonical bytes, whose SHA-256 is its <see cref="ManifestReceipt.ContentHash"/>.</summary>
    /// <remarks>
    /// <para>
    /// The members, in this order: <c>formatVersion</c>, <c>attemptId</c>, <c>activationId</c>, <c>unitBinding</c>,
    /// <c>members</c> (each <c>blobName</c>, <c>contentHash</c>, then <c>predecessor</c> with its own <c>blobName</c> and
    /// <c>contentHash</c>, omitted at genesis), <c>affectedKeys</c> in canonical lock order (each <c>class</c> as its
    /// number, <c>keyed</c>, <c>keyId</c> and <c>keyFormatVersion</c>) and <c>dependencies</c> (each <c>attemptId</c>
    /// and <c>contentHash</c>). The text rules are <see cref="EvidenceFormat"/>'s; version 1 is a stable candidate,
    /// changed only by an explicit design ruling with updated vectors and an impact assessment.
    /// </para>
    /// <para>
    /// The Part 1 candidate emits no <c>controlKeys</c> member and its decoder refuses one wherever it occurs, an empty
    /// array included. The member is reserved immediately after <c>affectedKeys</c> and before <c>dependencies</c>, omitted
    /// when empty, for the control evidence that must exist before the final v1 freeze (decisions, Addendum 14, #180; #187).
    /// </para>
    /// <para>Every manifest the constructor accepts encodes within <see cref="MaxManifestBytes"/>.</para>
    /// </remarks>
    /// <returns>The canonical bytes, owned by the caller.</returns>
    public byte[] Encode()
    {
        var writer = new CanonicalJson.Writer();
        writer.StartObject();
        writer.Property("formatVersion"u8);
        writer.Int64(EvidenceFormat.Version);
        writer.Property("attemptId"u8);
        writer.Guid(AttemptId);
        writer.Property("activationId"u8);
        writer.Guid(ActivationId);
        writer.Property("unitBinding"u8);
        writer.String(UnitBinding);

        writer.Property("members"u8);
        writer.StartArray();
        foreach (ManifestMember member in Members)
        {
            writer.StartObject();
            WriteReceipt(writer, member.Receipt);
            if (member.Predecessor is { } predecessor)
            {
                writer.Property("predecessor"u8);
                writer.StartObject();
                WriteReceipt(writer, predecessor);
                writer.EndObject();
            }

            writer.EndObject();
        }

        writer.EndArray();

        writer.Property("affectedKeys"u8);
        writer.StartArray();
        foreach (PlacementLockKey key in AffectedKeys.Keys)
        {
            writer.StartObject();
            writer.Property("class"u8);
            writer.Int64((int)key.Class);
            writer.Property("keyed"u8);
            writer.String(key.Keyed);
            writer.Property("keyId"u8);
            writer.String(key.KeyId);
            writer.Property("keyFormatVersion"u8);
            writer.Int64(PlacementLockKey.FormatVersion);
            writer.EndObject();
        }

        writer.EndArray();

        writer.Property("dependencies"u8);
        writer.StartArray();
        foreach (ManifestReceipt dependency in Dependencies)
        {
            writer.StartObject();
            writer.Property("attemptId"u8);
            writer.Guid(dependency.AttemptId);
            writer.Property("contentHash"u8);
            writer.String(dependency.ContentHash);
            writer.EndObject();
        }

        writer.EndArray();
        writer.EndObject();
        return writer.ToArray();
    }

    private static void WriteReceipt(CanonicalJson.Writer writer, EvidenceReceipt receipt)
    {
        writer.Property("blobName"u8);
        writer.String(receipt.BlobName);
        writer.Property("contentHash"u8);
        writer.String(receipt.ContentHash);
    }

    private static EvidenceReceipt ReadReceipt(ref Utf8JsonReader reader)
    {
        CanonicalJson.Property(ref reader, "blobName"u8);
        string blobName = CanonicalJson.String(ref reader);
        CanonicalJson.Property(ref reader, "contentHash"u8);
        return new EvidenceReceipt(blobName, CanonicalJson.String(ref reader));
    }

    // The one canonical dependency order: the ordinal order of the lowercase D form, the order the encoded attempt IDs
    // sort in as text. Guid.CompareTo happens to agree (it compares the fields unsigned, in printed order); SQL Server's
    // uniqueidentifier order and byte-array order do not, so a list sorted by either is refused.
    private static int CompareAttempts(Guid x, Guid y) => string.CompareOrdinal(x.ToString("D"), y.ToString("D"));
}
