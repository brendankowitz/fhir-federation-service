using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// An <see cref="IPlacementCatalog"/> write met an expected occupancy or state conflict, for example a reservation of
/// an identity that already has a row, or a transition whose expected row no longer matches.
/// </summary>
/// <remarks>
/// <para>
/// The host maps <see cref="Reason"/> exactly as it maps a router <see cref="Reject"/>. A conflict is an answer from a
/// healthy catalog; provider failure, inconsistent data and unknown commit outcomes are
/// <see cref="PlacementUnavailableException"/> instead.
/// </para>
/// <para>Its message names only the reason; it never holds a key, owner, alias or resource id.</para>
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "A conflict is meaningless without its reason, and a free-form message could carry placement data, so the reason is the only constructor input.")]
public sealed class PlacementConflictException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PlacementConflictException"/> class.</summary>
    /// <param name="reason">Why the write conflicted.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reason"/> is undefined.</exception>
    public PlacementConflictException(PlacementRejectReason reason)
        : base(Describe(reason))
    {
        Reason = reason;
    }

    /// <summary>Gets why the write conflicted.</summary>
    public PlacementRejectReason Reason { get; }

    private static string Describe(PlacementRejectReason reason) =>
        Enum.IsDefined(reason)
            ? $"Placement conflict: {reason}."
            : throw new ArgumentOutOfRangeException(nameof(reason), reason, "Undefined placement reject reason.");
}
