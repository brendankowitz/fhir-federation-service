using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The top-level interaction a dispatch performs, which decides how its response is classified and is frozen with its
/// <see cref="AdmissionBinding"/>.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Zero is deliberately undefined so a default value is never an interaction.")]
public enum DispatchInteraction
{
    /// <summary>A create at the reserved ID.</summary>
    Create = 1,

    /// <summary>A conditional update that cannot create; an upsert is never an update here (V1 rejects upserts).</summary>
    Update = 2,

    /// <summary>A conditional delete.</summary>
    Delete = 3,

    /// <summary>A whole frozen transaction.</summary>
    Transaction = 4,
}

/// <summary>
/// Maps a dispatch response to Applied or indeterminate (<see langword="null"/>). It never returns
/// <see cref="DispatchFact.Finished"/>, <see cref="DispatchFact.DefinitelyNotApplied"/> or
/// <see cref="DispatchFact.SucceededNoChange"/>.
/// </summary>
/// <remarks>
/// <para>
/// The result is input to the unit's verification, never proof on its own: the unit still binds it to the exact
/// dispatch scope through <see cref="DispatchEvidence"/> and authenticates the durable records before any transition.
/// </para>
/// <para>
/// The create rules below hold only under a backend profile that provides a sound create-only write, and neither
/// declared profile does (<see cref="WriteProfileManifest.IgnixaPinned"/>, <see cref="WriteProfileManifest.MsFhir5284"/>).
/// On the pinned Ignixa backend no create is certified at most once. On the Microsoft FHIR Server the sentinel create is
/// a conditional update, which this classifier does not classify: it is always indeterminate. Live create and V6 import
/// dispatch stay unavailable on both. This is a documented constraint, not a code guard: every create already carries a
/// sentinel (<see cref="DispatchCorroboration.Created"/> refuses one without), so refusing sentinel-bearing creates
/// here would refuse every create on every profile, including a future one that certifies a sound create-only write.
/// </para>
/// <para>
/// Only these are Applied: create <c>201</c> whose <c>Location</c> is exactly the reserved resource's full URL on its
/// shard, <c>{fullUrl}</c> or <c>{fullUrl}/_history/{vid}</c> (<see cref="DispatchCorroboration.Created"/>); update
/// <c>200</c> or <c>204</c> whose <c>ETag</c> names a version other than the <c>If-Match</c> version
/// (<see cref="DispatchCorroboration.Updated"/>); delete <c>200</c> or <c>204</c>, only when the write profile certifies
/// <see cref="WriteCapability.Delete"/>; transaction <c>200</c> whose response entries match the frozen entries one to
/// one, in order, each with its own success: create <c>201</c> at its reserved full URL, update <c>200</c> with a new
/// version, delete <c>200</c> or <c>204</c> (<see cref="DispatchCorroboration.Entries"/>), and, when any entry is a
/// delete, only when the profile certifies <see cref="WriteCapability.Delete"/>. All three corroborations are bound to
/// the dispatch's <see cref="AdmissionBinding"/> identities and to the exact <see cref="DispatchScope"/> they were built
/// for; a corroboration for any other scope makes the response indeterminate, before any status rule applies. Every
/// other status, interaction or missing corroboration is indeterminate, including create <c>200</c>/<c>204</c>, update
/// <c>201</c>, an update whose <c>ETag</c> is missing, malformed or names the <c>If-Match</c> version, transaction
/// <c>206</c>/<c>207</c>, <c>202</c> anywhere, and every <c>1xx</c> and <c>3xx</c>.
/// </para>
/// <para>
/// A delete success is attributable only on a profile that certifies <see cref="WriteCapability.Delete"/>: that the
/// backend enforces the <c>If-Match</c> version atomically on <c>DELETE</c>, and answers success only when this request
/// performed the deletion, never for a resource already deleted. Otherwise a retried, proxied or queued copy, or another
/// writer, may have deleted it first, so the success is indeterminate, never DefinitelyNotApplied and never Retired.
/// Neither declared profile declares it. The profile decides nothing else here.
/// </para>
/// <para>
/// The <c>Location</c> check compares scheme and authority (including any port the canonical full URL carries)
/// case-insensitively and the path ordinally. The version is exactly one path segment: <c>{vid}</c> is non-empty and
/// holds no <c>/</c>, so nothing may follow it. It fails closed on a relative or prefixed reference, a foreign base,
/// user info, a port the canonical URL does not carry, a query, a fragment, a trailing slash, an empty or nested
/// version, or a <c>_history</c> segment in another case.
/// </para>
/// <para>
/// Every rejection and every absence of a response is indeterminate on every profile; DefinitelyNotApplied never comes
/// from a status. A retried, proxied or queued copy may have applied first, so create 409/412 at the reserved ID,
/// update 412, delete 404/410/412 and transaction rejections say nothing about this dispatch's effect.
/// DefinitelyNotApplied comes only from the holder's <see cref="NotSentProof"/> or a covering fence plus drained
/// history. SucceededNoChange is unreachable here: it needs a certified
/// <see cref="WriteCapability.BackendNoOpAttribution"/> and the backend's attribution, and the classifier has no
/// attribution input. Indeterminate keeps the operation Dispatched until Unknown is due, keeps reservations and
/// barriers, and never resends.
/// </para>
/// </remarks>
internal static class DispatchOutcomeClassifier
{
    /// <summary>Classifies one response; <paramref name="status"/> is null when no response arrived.</summary>
    /// <param name="scope">
    /// The exact dispatch being classified. If a supplied corroboration was built for any other scope, the response is
    /// indeterminate, whatever the status.
    /// </param>
    /// <param name="interaction">The interaction that was dispatched.</param>
    /// <param name="status">The HTTP status, or null when no response arrived.</param>
    /// <param name="corroboration">
    /// The response content a create, update or transaction success needs. For a single delete only its scope is
    /// checked: a corroboration for another dispatch still makes the result indeterminate.
    /// </param>
    /// <param name="profile">
    /// The write profile of the backend's pinned build. Used only for the delete gate: a delete success, alone or as a
    /// transaction entry, is Applied only when it certifies <see cref="WriteCapability.Delete"/>.
    /// </param>
    /// <returns>Applied, or null when the response is indeterminate.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> or <paramref name="profile"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The interaction is undefined or the status is not an HTTP status.</exception>
    internal static DispatchFact? Classify(
        DispatchScope scope,
        DispatchInteraction interaction,
        int? status,
        DispatchCorroboration? corroboration,
        WriteProfileManifest profile)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(profile);
        if (!Enum.IsDefined(interaction))
        {
            throw new ArgumentOutOfRangeException(nameof(interaction));
        }

        if (status is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        // Evidence for another dispatch taints the whole classification, before any status rule is considered.
        if (corroboration is not null && !corroboration.MatchesScope(scope))
        {
            return null;
        }

        bool deleteAttributable = profile.IsCertified(WriteCapability.Delete);
        bool applied = (interaction, status) switch
        {
            (DispatchInteraction.Create, 201) => corroboration?.NamesReservedIdentity == true,
            (DispatchInteraction.Update, 200 or 204) => corroboration?.NewVersionAttributed == true,
            (DispatchInteraction.Delete, 200 or 204) => deleteAttributable,
            (DispatchInteraction.Transaction, 200) =>
                corroboration is { EveryFrozenEntryApplied: true } entries && (!entries.HasDeleteEntry || deleteAttributable),
            _ => false,
        };
        return applied ? DispatchFact.Applied : null;
    }
}
