using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Placement.Sql.Units;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>Drafts for a unit's registered changes, as a provider builds them, so a commit reaches past the draft match.</summary>
internal static class UnitDrafts
{
    private static readonly IReadOnlyDictionary<string, string> NoFacts = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>One draft per registered change, in order, with the change's position, target and payload and no facts.</summary>
    /// <param name="unit">The unit whose changes to draft.</param>
    /// <returns>The drafts.</returns>
    public static EvidenceDraft[] Of(SqlPlacementUnitOfWork unit) =>
        [.. unit.Changes.Select(change => new EvidenceDraft(
            change.Stream, change.RecordKey, change.Transition, change.Target, unit.ActivationId, change.Sequence, DateTimeOffset.UtcNow, NoFacts, change.Payload))];
}
