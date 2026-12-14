namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>How one owner's inventory read ended, which decides what its rows can prove.</summary>
internal enum InventoryEnd
{
    /// <summary>Every row was read: what the rows lack is absent from the owner.</summary>
    Complete,

    /// <summary>The per-search row bound was reached with more pages remaining: the rows are a prefix, never proof of absence.</summary>
    RowCap,

    /// <summary>The run's call, byte or row budget or its deadline ran out during or before the read: the rows are a prefix.</summary>
    Budget,
}
