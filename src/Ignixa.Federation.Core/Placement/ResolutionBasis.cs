namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Which certified basis resolved an Unknown dispatch, recorded from the resolve method that made the transition and
/// never taken from a caller.
/// </summary>
internal enum ResolutionBasis
{
    /// <summary>A covering fence plus drain: <see cref="DispatchState.Resolve(DispatchFenceProof, DispatchEvidence)"/>.</summary>
    Physical = 1,

    /// <summary>
    /// A monotonic proof under a certified write capability:
    /// <see cref="DispatchState.Resolve(MonotonicDispatchProof, BackendLineage, Shards.WriteProfileManifest)"/>.
    /// </summary>
    Monotonic = 2,

    /// <summary>The original holder's NotSent: <see cref="DispatchState.ResolveNotSent"/>.</summary>
    HolderNotSent = 3,

    /// <summary>The original holder's late Applied: <see cref="DispatchState.ResolveLateApplied"/>.</summary>
    HolderLateApplied = 4,
}
