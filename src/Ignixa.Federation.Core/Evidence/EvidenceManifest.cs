using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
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
public sealed class EvidenceManifest
{
    /// <summary>Captures actual durable members, the complete frozen lock set and prior manifest dependencies.</summary>
    /// <param name="attemptId">The physical attempt.</param>
    /// <param name="activationId">The writing activation.</param>
    /// <param name="unitBinding">The unit binding; see <see cref="ComputeUnitBinding"/>.</param>
    /// <param name="members">Every durable member in dependency order; copied.</param>
    /// <param name="affectedKeys">
    /// The unit's complete frozen <see cref="IPlacementUnitOfWork.Locks"/>, already canonical: nonempty, distinct,
    /// in canonical lock order and from one identity-key lineage. It is checked, never normalized, so a persisted
    /// manifest that is not canonical is rejected rather than repaired. Copied.
    /// </param>
    /// <param name="dependencies">The exact prior manifests this unit relies on; copied.</param>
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
        if (Dependencies.Any(d => d is null || d.AttemptId == attemptId)
            || Dependencies.DistinctBy(d => d.AttemptId).Count() != Dependencies.Count)
        {
            throw new ArgumentException("Expected distinct prior attempts.", nameof(dependencies));
        }

        if (Members.Count == 0)
        {
            throw new ArgumentException("An unchanged unit has no manifest.", nameof(members));
        }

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
                : member.Predecessor is { } external && !Dependencies.Any(d => d.AttemptId == external.AttemptId))
            {
                throw new ArgumentException("Missing or inconsistent predecessor dependency.", nameof(members));
            }

            heads[chain] = member.Receipt;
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
    /// entry and every evidence head. It holds no reversible bytes. Pending-seal obligations persist the same set
    /// (plus, for a control change, the control keys the manifest records beside it, which are never locked), and
    /// recovery reacquires exactly this set.
    /// </summary>
    public PlacementLockSet AffectedKeys { get; }

    /// <summary>Gets the exact prior manifests this unit relies on.</summary>
    public IReadOnlyList<ManifestReceipt> Dependencies { get; }

    /// <summary>
    /// Gets the receipts of the Placement-stream members, the catalog's effective changes, in manifest order. Their count
    /// is n, the number of catalog versions the unit's committed range must cover (version First + i maps to the i-th);
    /// it is derived here, never supplied by a caller. Empty for a ledger-only unit.
    /// </summary>
    public IReadOnlyList<EvidenceReceipt> CatalogMutations { get; }

    /// <summary>
    /// Computes the unit binding that every record of a frozen unit carries: SHA-256 over the length-prefixed domain
    /// <c>Ignixa.Federation/unitBinding/v1</c> followed, for each change in order, by its stream name, keyed record key
    /// bytes, big-endian sequence and transition.
    /// </summary>
    /// <remarks>
    /// Only the logical membership participates; the activation, time and facts do not. The inputs are already keyed
    /// record identifiers, so the binding reveals no guessable identifier.
    /// </remarks>
    /// <param name="changes">The nonempty frozen changes in dependency order.</param>
    /// <returns>64 lowercase hex characters.</returns>
    public static string ComputeUnitBinding(IReadOnlyList<EvidenceDraft> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
        {
            throw new ArgumentException("An unchanged unit has no binding.", nameof(changes));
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
}
