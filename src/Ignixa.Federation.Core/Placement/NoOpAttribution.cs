namespace Ignixa.Federation.Core.Placement;

/// <summary>Who established that a mutation changed nothing.</summary>
internal enum NoOpAttribution
{
    /// <summary>
    /// The gateway decided before dispatch that the mutation was a no-op. Nothing was sent, so this is admission state,
    /// never <see cref="DispatchEvidence"/>.
    /// </summary>
    GatewayEliminated = 1,

    /// <summary>The backend attributably reported that the dispatch succeeded without a change.</summary>
    BackendReported = 2,
}
