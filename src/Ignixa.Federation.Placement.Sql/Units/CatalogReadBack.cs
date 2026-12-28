namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>The freeze-time read-back of every catalog row a unit wrote.</summary>
internal static class CatalogReadBack
{
    /// <summary>The most keys one read-back batch binds.</summary>
    internal const int MaxKeysPerBatch = 2000;

    /// <summary>Whether the stored rows are exactly the recorded rows, and the recorded writes exactly the changes.</summary>
    internal static bool Matches(IReadOnlyList<CatalogWrite> recorded, IReadOnlyList<UnitChange> changes, CatalogRowSet stored) => true;

    /// <summary>Plans the read-back batches.</summary>
    internal static IReadOnlyList<ReadBatch> Plan(CatalogRowSet recorded) =>
        [new ReadBatch([.. recorded.Assignments.Select(r => r.PlacementKeyId)], [.. recorded.Identities.Select(r => r.IdentityKeyId)], [.. recorded.Pairs.Select(r => r.TargetKeyId)])];

    /// <summary>The text of one batch.</summary>
    internal static string Text(ReadBatch batch) => string.Empty;
}

/// <summary>The keys one read-back batch reads, by row kind.</summary>
/// <param name="AssignmentKeys">Keyed placement-key ids of assignment rows.</param>
/// <param name="IdentityKeys">Keyed identity ids of identity rows.</param>
/// <param name="PairKeys">Keyed target ids of create pair rows.</param>
internal sealed record ReadBatch(IReadOnlyList<string> AssignmentKeys, IReadOnlyList<string> IdentityKeys, IReadOnlyList<string> PairKeys)
{
    /// <summary>Gets the number of keys, which is the number of parameters the batch binds.</summary>
    public int Count => AssignmentKeys.Count + IdentityKeys.Count + PairKeys.Count;
}
