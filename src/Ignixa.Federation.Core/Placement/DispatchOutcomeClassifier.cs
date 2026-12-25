namespace Ignixa.Federation.Core.Placement;

/// <summary>The interaction a dispatch performed, which decides how its response is classified.</summary>
internal enum DispatchInteraction
{
    /// <summary>A create at the reserved ID.</summary>
    Create = 1,

    /// <summary>A conditional update.</summary>
    Update = 2,

    /// <summary>A conditional delete.</summary>
    Delete = 3,

    /// <summary>A whole frozen transaction.</summary>
    Transaction = 4,
}

/// <summary>
/// Maps a dispatch response to Applied, DefinitelyNotApplied or indeterminate (<see langword="null"/>). It never
/// returns <see cref="DispatchFact.Finished"/>.
/// </summary>
/// <remarks>
/// A rejection status alone never proves a dispatch had no effect: a retried, proxied or queued copy may have
/// applied first, so create 409/412 at the reserved ID, update 412, delete 404/410/412 and transaction rejections
/// are indeterminate without a <see cref="WholeDispatchCertification"/>. Indeterminate keeps the operation
/// Dispatched until Unknown is due, keeps reservations and barriers, and never resends. A completed 2xx other than
/// 202 is Applied; a 2xx contradicts a no-effect certification and is indeterminate. The caller still binds the
/// resulting fact to the exact dispatch scope through <see cref="DispatchEvidence"/>.
/// </remarks>
internal static class DispatchOutcomeClassifier
{
    /// <summary>Classifies one response; <paramref name="status"/> is null when no response arrived.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The interaction is undefined or the status is not an HTTP status.</exception>
    internal static DispatchFact? Classify(DispatchInteraction interaction, int? status, WholeDispatchCertification? certification)
    {
        if (!Enum.IsDefined(interaction))
        {
            throw new ArgumentOutOfRangeException(nameof(interaction));
        }

        if (status is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        bool success = status is >= 200 and < 300;
        if (certification is null)
        {
            return success && status != 202 ? DispatchFact.Applied : null;
        }

        bool rejection = status is >= 400 and < 500;
        return certification.Basis switch
        {
            WholeDispatchBasis.AtMostOnceRejection when rejection => DispatchFact.DefinitelyNotApplied,
            WholeDispatchBasis.IndependentNoEffect when !success => DispatchFact.DefinitelyNotApplied,
            _ => null,
        };
    }
}
