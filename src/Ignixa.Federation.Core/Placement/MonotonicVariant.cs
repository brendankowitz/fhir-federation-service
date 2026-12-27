namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The kind of a monotonic dispatch proof: a read of backend state that only the dispatch's own success could produce.
/// These are persisted tags; only <see cref="IfMatchUpdateApplied"/> has a proof class. A NotApplied variant settles
/// nothing, since no backend read proves that no copy of a dispatch can still apply.
/// </summary>
internal enum MonotonicVariant
{
    /// <summary>The successor of the <c>If-Match</c> version, attributed to the dispatch; see <see cref="Placement.IfMatchUpdateApplied"/>.</summary>
    IfMatchUpdateApplied = 1,

    /// <summary>
    /// Reserved. The sentinel is a catalog reservation used in a search criterion, not an attribution marker stored at
    /// the create target, so the observation is not defined yet; no proof class consumes this tag until a later spec
    /// defines it.
    /// </summary>
    SentinelCreateApplied = 2,

    /// <summary>Every frozen entry's attributed effect. No proof class yet.</summary>
    TransactionApplied = 3,

    /// <summary>The <c>If-Match</c> version still current. Recorded only; it can never resolve a dispatch.</summary>
    IfMatchUpdateNotApplied = 4,
}
