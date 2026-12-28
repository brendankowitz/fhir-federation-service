using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// What one committed unit wrote, rebuilt from its sealed evidence alone (<see cref="ClaimEvidence.RebuildUnit"/>): the
/// claims the ledger wrote, the assignments and reserved pairs the catalog wrote for their creates, and the catalog
/// version the committed range gave each catalog member.
/// </summary>
/// <remarks>
/// Nothing here is persisted: each claim is at version 0, and the catalog rows take their versions from
/// <see cref="CatalogVersions"/>. A recovery that writes them must first raise the catalog counter to at least
/// <see cref="MinimumCatalogCounter"/>, so no later commit allocates a version this unit already used.
/// </remarks>
public sealed class RebuiltUnit
{
    internal RebuiltUnit(
        IReadOnlyList<LedgerRecord> claims,
        IReadOnlyList<Assignment> assignments,
        IReadOnlyList<ReservedCreate> pairs,
        IReadOnlyList<(EvidenceReceipt Member, long Version)> catalogVersions,
        long minimumCatalogCounter)
    {
        Claims = claims;
        Assignments = assignments;
        Pairs = pairs;
        CatalogVersions = catalogVersions;
        MinimumCatalogCounter = minimumCatalogCounter;
    }

    /// <summary>
    /// Gets every claim the unit committed, each <c>Claimed</c> at version 0, in the manifest's order of their
    /// <c>ClaimFacts</c> records (a <c>Claimed</c> record's own position does not order its claim).
    /// </summary>
    public IReadOnlyList<LedgerRecord> Claims { get; }

    /// <summary>
    /// Gets the assignments the unit created, each of a key one of its creates places by, first claimed (placement epoch
    /// 1, revision 1), in the manifest's order of their <c>Assigned</c> records. Empty when every create placed under an
    /// existing assignment.
    /// </summary>
    public IReadOnlyList<Assignment> Assignments { get; }

    /// <summary>
    /// Gets the pair each create reserved, in the manifest's order of their claims' <c>ClaimFacts</c> records and, within a
    /// claim, entry order.
    /// </summary>
    public IReadOnlyList<ReservedCreate> Pairs { get; }

    /// <summary>
    /// Gets each catalog member with the version the committed range gave it: the range's first version plus the
    /// member's position among the manifest's catalog members (<see cref="CommitSeal.Mutations"/>).
    /// </summary>
    public IReadOnlyList<(EvidenceReceipt Member, long Version)> CatalogVersions { get; }

    /// <summary>
    /// Gets the least value the catalog counter must hold once the unit is restored: the range's last version, or 0 for a
    /// unit with no catalog member.
    /// </summary>
    public long MinimumCatalogCounter { get; }
}
