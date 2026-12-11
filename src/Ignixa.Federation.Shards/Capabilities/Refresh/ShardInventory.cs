namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>One owner's inventory of one type: its rows and whether it reached the end within the per-search ceiling.</summary>
internal sealed record ShardInventory(List<ReferenceRow> Rows, bool Complete);
