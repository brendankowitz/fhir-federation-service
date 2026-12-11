namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>One owner's inventory of one type: the rows read, decoded as they arrived, and how the read ended.</summary>
internal sealed record ShardInventory(List<ReferenceRow> Rows, InventoryEnd End)
{
    /// <summary>Gets whether every row was read, so that what the rows lack is proven absent.</summary>
    public bool Complete => End == InventoryEnd.Complete;
}