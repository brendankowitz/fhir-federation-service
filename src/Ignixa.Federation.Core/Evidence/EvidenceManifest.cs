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
    /// <summary>Captures actual durable members, all affected lock keys and prior manifest dependencies.</summary>
    public EvidenceManifest(Guid attemptId, Guid activationId, string unitBinding, IReadOnlyList<ManifestMember> members,
        IReadOnlyList<string> affectedKeys, IReadOnlyList<ManifestReceipt> dependencies)
    {
        AttemptId = EvidenceGuard.Nonempty(attemptId, nameof(attemptId));
        ActivationId = EvidenceGuard.Nonempty(activationId, nameof(activationId));
        UnitBinding = EvidenceGuard.Sha256Hex(unitBinding, nameof(unitBinding));
        Members = Array.AsReadOnly(members.ToArray());
        AffectedKeys = Array.AsReadOnly(affectedKeys.ToArray());
        Dependencies = Array.AsReadOnly(dependencies.ToArray());
        if (AffectedKeys.Count == 0 || AffectedKeys.Distinct(StringComparer.Ordinal).Count() != AffectedKeys.Count)
        {
            throw new ArgumentException("Expected the complete distinct affected key set.", nameof(affectedKeys));
        }

        foreach (string key in AffectedKeys)
        {
            EvidenceGuard.EvenLowerHex(key, nameof(affectedKeys));
        }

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
    }

    /// <summary>Gets the physical attempt.</summary>
    public Guid AttemptId { get; }

    /// <summary>Gets the writing activation.</summary>
    public Guid ActivationId { get; }

    /// <summary>Gets the digest of the ordered logical positions and transitions.</summary>
    public string UnitBinding { get; }

    /// <summary>Gets every change, including ledger-only changes, in dependency order.</summary>
    public IReadOnlyList<ManifestMember> Members { get; }

    /// <summary>Gets all canonical framed lock identifiers as lowercase hex, including absent keys and heads.</summary>
    public IReadOnlyList<string> AffectedKeys { get; }

    /// <summary>Gets the exact prior manifests this unit relies on.</summary>
    public IReadOnlyList<ManifestReceipt> Dependencies { get; }
}
