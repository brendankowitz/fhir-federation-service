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
/// <para>
/// The result is input to the unit's verification, never proof on its own: the unit still binds it to the exact
/// dispatch scope through <see cref="DispatchEvidence"/> and authenticates the durable records before any transition.
/// </para>
/// <para>
/// The create rules below, an Applied <c>201</c> and a certified create rejection alike, hold only under a backend
/// profile that provides a sound create-only write. The pinned Ignixa backend does not, so no create is certified at
/// most once on it, and live create and V6 import dispatch stay unavailable there.
/// </para>
/// <para>
/// Without a certification only these are Applied: create <c>201</c> whose <c>Location</c> is exactly the reserved
/// resource's full URL on its shard, <c>{fullUrl}</c> or <c>{fullUrl}/_history/{vid}</c>
/// (<see cref="DispatchCorroboration.Created"/>); update or delete <c>200</c> or <c>204</c>; transaction <c>200</c>
/// whose response entries match the frozen entries one to one, in order, each with its own success: create
/// <c>201</c> at its reserved full URL, update <c>200</c>, delete <c>200</c> or <c>204</c>
/// (<see cref="DispatchCorroboration.Entries"/>). Both corroborations are bound to the dispatch's
/// <see cref="AdmissionBinding"/> identities and to the exact <see cref="DispatchScope"/> they were built for; a
/// corroboration or certification for any other scope makes the response indeterminate, even beside valid same-scope
/// evidence and before any status rule applies. Every other status, interaction or missing corroboration is
/// indeterminate, including create <c>200</c>/<c>204</c>, update <c>201</c>, transaction <c>206</c>/<c>207</c>,
/// <c>202</c> anywhere, and every <c>1xx</c> and <c>3xx</c>.
/// </para>
/// <para>
/// The <c>Location</c> check compares scheme and authority (including any port the canonical full URL carries)
/// case-insensitively and the path ordinally. The version is exactly one path segment: <c>{vid}</c> is non-empty and
/// holds no <c>/</c>, so nothing may follow it. It fails closed on a relative or prefixed reference, a foreign base,
/// user info, a port the canonical URL does not carry, a query, a fragment, a trailing slash, an empty or nested
/// version, or a <c>_history</c> segment in another case.
/// </para>
/// <para>
/// A rejection status alone never proves a dispatch had no effect: a retried, proxied or queued copy may have
/// applied first, so create 409/412 at the reserved ID, update 412, delete 404/410/412 and transaction rejections
/// are indeterminate without a <see cref="WholeDispatchCertification"/>. With a certification any <c>2xx</c>
/// contradicts its no-effect claim and is indeterminate. Indeterminate keeps the operation Dispatched until Unknown
/// is due, keeps reservations and barriers, and never resends.
/// </para>
/// </remarks>
internal static class DispatchOutcomeClassifier
{
    /// <summary>Classifies one response; <paramref name="status"/> is null when no response arrived.</summary>
    /// <param name="scope">
    /// The exact dispatch being classified. If a supplied certification or corroboration was built for any other scope,
    /// the response is indeterminate, whatever the status and any other evidence supplied.
    /// </param>
    /// <param name="interaction">The interaction that was dispatched.</param>
    /// <param name="status">The HTTP status, or null when no response arrived.</param>
    /// <param name="certification">The whole-dispatch certification for the exact scope, if any.</param>
    /// <param name="corroboration">
    /// The response content a create or transaction success needs; ignored for update and delete.
    /// </param>
    /// <returns>The fact, or null when the response is indeterminate.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The interaction is undefined or the status is not an HTTP status.</exception>
    internal static DispatchFact? Classify(
        DispatchScope scope,
        DispatchInteraction interaction,
        int? status,
        WholeDispatchCertification? certification,
        DispatchCorroboration? corroboration)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!Enum.IsDefined(interaction))
        {
            throw new ArgumentOutOfRangeException(nameof(interaction));
        }

        if (status is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        // Evidence for another dispatch taints the whole classification: one foreign piece makes the response
        // indeterminate even beside valid same-scope evidence, before any status rule is considered.
        if ((corroboration is not null && !corroboration.MatchesScope(scope))
            || (certification is not null && certification.Scope != scope))
        {
            return null;
        }

        if (certification is null)
        {
            bool applied = (interaction, status) switch
            {
                (DispatchInteraction.Create, 201) => corroboration?.NamesReservedIdentity == true,
                (DispatchInteraction.Update or DispatchInteraction.Delete, 200 or 204) => true,
                (DispatchInteraction.Transaction, 200) => corroboration?.EveryFrozenEntryApplied == true,
                _ => false,
            };
            return applied ? DispatchFact.Applied : null;
        }

        bool success = status is >= 200 and < 300;
        bool rejection = status is >= 400 and < 500;
        return certification.Basis switch
        {
            WholeDispatchBasis.AtMostOnceRejection when rejection => DispatchFact.DefinitelyNotApplied,
            WholeDispatchBasis.IndependentNoEffect when !success => DispatchFact.DefinitelyNotApplied,
            _ => null,
        };
    }
}
