namespace Ignixa.Federation.Core.Placement;

/// <summary>Which canonical framed identity a <see cref="PlacementFrame"/> holds.</summary>
internal enum PlacementFrameKind
{
    /// <summary>The ledger frame from <see cref="PlacementFrame.Ledger"/>.</summary>
    Ledger = 1,

    /// <summary>A placement key's canonical bytes, from <see cref="PlacementFrame.Placement"/>.</summary>
    PlacementKey = 2,

    /// <summary>The exact identity frame from <see cref="PlacementFrame.Exact"/>.</summary>
    ExactIdentity = 3,

    /// <summary>The chain frame from <see cref="PlacementFrame.Chain"/>.</summary>
    Chain = 4,
}
